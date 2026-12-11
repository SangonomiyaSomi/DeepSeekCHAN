using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Imaging.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Imaging;

public sealed class Choice
{
    public Choice(string value, string display) { Value = value; Display = display; }
    public string Value { get; }
    public string Display { get; }
}

public sealed class DeviceChoice
{
    public DeviceChoice(string id, string display) { Id = id; Display = display; }
    public string Id { get; }
    public string Display { get; }
}

public sealed partial class GeneralImageView : UserControl
{
    private readonly ObservableCollection<string> _sources = new();
    private readonly List<DiscDeviceInfo> _devices = new();
    private CancellationTokenSource? _cts;
    private bool _initialized;
    private bool _busy;

    public GeneralImageView()
    {
        InitializeComponent();
        SourceList.ItemsSource = _sources;
        UpdateSourceEmptyState();

        FillChoices(ModeBox, new[]
        {
            new Choice(nameof(NativeImageMode.BuildImageFile), Loc.Get("L.Imaging.General.Modes.BuildImageFile")),
            new Choice(nameof(NativeImageMode.BuildDevice), Loc.Get("L.Imaging.General.Modes.BuildDevice")),
            new Choice(nameof(NativeImageMode.WriteImage), Loc.Get("L.Imaging.General.Modes.WriteImage")),
            new Choice(nameof(NativeImageMode.ReadDisc), Loc.Get("L.Imaging.General.Modes.ReadDisc")),
            new Choice(nameof(NativeImageMode.VerifyDisc), Loc.Get("L.Imaging.General.Modes.VerifyDisc")),
            new Choice(nameof(NativeImageMode.Discovery), Loc.Get("L.Imaging.General.Modes.Discovery")),
        });
        FillChoices(FileSystemBox, new[]
        {
            new Choice("1", Loc.Get("L.Imaging.Native.Fs.Iso")),
            new Choice("3", Loc.Get("L.Imaging.Native.Fs.IsoJoliet")),
            new Choice("7", Loc.Get("L.Imaging.Native.Fs.IsoJolietUdf")),
            new Choice("4", Loc.Get("L.Imaging.Native.Fs.Udf")),
        });
        FillChoices(BootPlatformBox, new[]
        {
            new Choice("0", Loc.Get("L.Imaging.Native.BootBios")),
            new Choice("239", Loc.Get("L.Imaging.Native.BootUefi")),
        });

        ModeBox.SelectedValue = nameof(NativeImageMode.BuildImageFile);
        FileSystemBox.SelectedValue = "3";
        BootPlatformBox.SelectedValue = "0";
        SpeedBox.Text = "0";
        CopiesBox.Text = "1";

        if (!AdminHelper.IsAdministrator)
        {
            AdminBar.Title = Loc.Get("L.Common.Warning");
            AdminBar.Message = Loc.Get("L.Imaging.AdminRequired");
            ElevateButton.Content = Loc.Get("L.Common.RestartAdmin");
            AdminBar.IsOpen = true;
        }

        Unloaded += (_, _) => { try { _cts?.Cancel(); } catch { } };
        _initialized = true;
        UpdateModeUi();
        StatusText.Text = Loc.Get("L.Common.Ready");
        _ = RefreshDevicesAsync();
    }

    private void UpdateSourceEmptyState()
    {
        SourceEmptyText.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void FillChoices(ComboBox box, IEnumerable<Choice> choices)
    {
        box.ItemsSource = choices.ToList();
        box.DisplayMemberPath = nameof(Choice.Display);
        box.SelectedValuePath = nameof(Choice.Value);
    }

    private NativeImageMode CurrentMode
    {
        get
        {
            var value = ModeBox.SelectedValue as string;
            return Enum.TryParse<NativeImageMode>(value, out var mode) ? mode : NativeImageMode.BuildImageFile;
        }
    }

    private NativeImageFileSystem CurrentFileSystem
    {
        get
        {
            var value = FileSystemBox.SelectedValue as string ?? "3";
            return int.TryParse(value, out var mask) ? (NativeImageFileSystem)mask : NativeImageFileSystem.Iso9660Joliet;
        }
    }

    private NativeBootPlatform CurrentBootPlatform
    {
        get
        {
            var value = BootPlatformBox.SelectedValue as string ?? "0";
            return value == "239" ? NativeBootPlatform.Uefi : NativeBootPlatform.Bios;
        }
    }

    private async Task RefreshDevicesAsync()
    {
        var sourceId = SourceDriveBox.SelectedValue as string;
        var destinationId = DestinationDriveBox.SelectedValue as string;
        try
        {
            var devices = await DiscDeviceService.ListAsync(CancellationToken.None);
            _devices.Clear();
            _devices.AddRange(devices);
        }
        catch (NativeImagingException)
        {
            _devices.Clear();
        }
        catch
        {
            _devices.Clear();
        }

        var choices = _devices.Select(d => new DeviceChoice(d.Id, DescribeDevice(d))).ToList();
        SourceDriveBox.ItemsSource = choices;
        DestinationDriveBox.ItemsSource = choices;
        SourceDriveBox.DisplayMemberPath = nameof(DeviceChoice.Display);
        SourceDriveBox.SelectedValuePath = nameof(DeviceChoice.Id);
        DestinationDriveBox.DisplayMemberPath = nameof(DeviceChoice.Display);
        DestinationDriveBox.SelectedValuePath = nameof(DeviceChoice.Id);

        if (choices.Count == 0)
        {
            SourceDriveBox.SelectedIndex = -1;
            DestinationDriveBox.SelectedIndex = -1;
            DriveHint.Text = Loc.Get("L.Imaging.General.NoDrive");
            DestinationHint.Text = Loc.Get("L.Imaging.General.NoDrive");
            DeviceEmptyText.Visibility = Visibility.Visible;
            DeviceList.ItemsSource = null;
        }
        else
        {
            SourceDriveBox.SelectedValue = sourceId ?? choices[0].Id;
            DestinationDriveBox.SelectedValue = destinationId ?? choices[0].Id;
            DriveHint.Text = string.Format(Loc.Get("L.Imaging.General.DriveCount"), choices.Count);
            DestinationHint.Text = string.Empty;
            DeviceEmptyText.Visibility = Visibility.Collapsed;
            DeviceList.ItemsSource = _devices.Select(d => DescribeDevice(d) + "  " + d.VolumePath).ToList();
        }
    }

    private static string DescribeDevice(DiscDeviceInfo device)
    {
        if (!string.IsNullOrWhiteSpace(device.VolumePath))
        {
            return device.DisplayName + " (" + device.VolumePath + ")";
        }

        return device.DisplayName + " (" + Loc.Get("L.Imaging.Native.NoMedia") + ")";
    }

    private void UpdateModeUi()
    {
        var mode = CurrentMode;
        var build = mode is NativeImageMode.BuildImageFile or NativeImageMode.BuildDevice;
        var write = mode is NativeImageMode.BuildDevice or NativeImageMode.WriteImage;

        BuildSourcePanel.Visibility = build ? Visibility.Visible : Visibility.Collapsed;
        ImageSourcePanel.Visibility = mode is NativeImageMode.WriteImage or NativeImageMode.VerifyDisc
            ? Visibility.Visible : Visibility.Collapsed;
        SourceDrivePanel.Visibility = mode is NativeImageMode.ReadDisc or NativeImageMode.VerifyDisc or NativeImageMode.Discovery
            ? Visibility.Visible : Visibility.Collapsed;

        DestinationCard.Visibility = mode is NativeImageMode.VerifyDisc or NativeImageMode.Discovery
            ? Visibility.Collapsed : Visibility.Visible;
        ImageDestinationPanel.Visibility = mode is NativeImageMode.BuildImageFile or NativeImageMode.ReadDisc
            ? Visibility.Visible : Visibility.Collapsed;
        DriveDestinationPanel.Visibility = mode is NativeImageMode.BuildDevice or NativeImageMode.WriteImage
            ? Visibility.Visible : Visibility.Collapsed;

        ImageOptionsCard.Visibility = build ? Visibility.Visible : Visibility.Collapsed;
        WriteOptionsCard.Visibility = write ? Visibility.Visible : Visibility.Collapsed;
        DiscoveryCard.Visibility = mode == NativeImageMode.Discovery ? Visibility.Visible : Visibility.Collapsed;

        ModeHint.Text = Loc.Get("L.Imaging.General.Hint." + mode);
        DestinationHint.Text = Loc.Get("L.Imaging.General.DestHint." + mode);
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        UpdateModeUi();
    }

    private void Drive_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
    }

    private void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
    }

    private void Field_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
    }

    private string EffectiveVolume(ComboBox combo, TextBox manual)
    {
        var device = FindDevice(combo, manual);
        if (device is not null && !string.IsNullOrWhiteSpace(device.VolumePath))
        {
            return device.VolumePath;
        }

        return manual.Text.Trim();
    }

    private DiscDeviceInfo? FindDevice(ComboBox combo, TextBox manual)
    {
        var id = combo.SelectedValue as string;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var byId = _devices.FirstOrDefault(d => d.Id == id);
            if (byId is not null) return byId;
        }

        var typed = manual.Text.Trim();
        if (typed.Length == 0) return null;
        var byVolume = _devices.FirstOrDefault(d =>
            string.Equals(d.VolumePath.TrimEnd('\\', '/'), typed.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        return byVolume ?? new DiscDeviceInfo(typed, typed, typed, string.Empty, string.Empty);
    }

    private NativeImageRequest? BuildImageRequest()
    {
        var destination = DestinationBox.Text.Trim();
        var boot = BootImageBox.Text.Trim();
        return new NativeImageRequest(
            _sources.ToList(),
            destination,
            CurrentFileSystem,
            VolumeLabelBox.Text.Trim(),
            boot.Length == 0 ? null : boot,
            CurrentBootPlatform,
            FlattenCheck.IsChecked == true);
    }

    private string? Validate()
    {
        var mode = CurrentMode;
        if (mode is NativeImageMode.BuildImageFile or NativeImageMode.BuildDevice)
        {
            if (_sources.Count == 0) return Loc.Get("L.Imaging.General.MissingSource");
            if (string.IsNullOrWhiteSpace(DestinationBox.Text) && mode == NativeImageMode.BuildImageFile)
                return Loc.Get("L.Imaging.General.MissingDestination");
            if (mode == NativeImageMode.BuildDevice && FindDevice(DestinationDriveBox, DestinationManualBox) is null)
                return Loc.Get("L.Imaging.General.MissingDrive");
        }

        if (mode == NativeImageMode.WriteImage)
        {
            if (string.IsNullOrWhiteSpace(ImageSourceBox.Text) || !File.Exists(ImageSourceBox.Text.Trim()))
                return Loc.Get("L.Imaging.General.MissingSource");
            if (FindDevice(DestinationDriveBox, DestinationManualBox) is null)
                return Loc.Get("L.Imaging.General.MissingDrive");
        }

        if (mode is NativeImageMode.ReadDisc or NativeImageMode.VerifyDisc)
        {
            if (string.IsNullOrWhiteSpace(EffectiveVolume(SourceDriveBox, SourceManualBox)))
                return Loc.Get("L.Imaging.General.MissingDrive");
        }

        if (mode == NativeImageMode.ReadDisc && string.IsNullOrWhiteSpace(DestinationBox.Text))
            return Loc.Get("L.Imaging.General.MissingDestination");

        if (mode == NativeImageMode.VerifyDisc && string.IsNullOrWhiteSpace(ImageSourceBox.Text))
            return Loc.Get("L.Imaging.General.MissingSource");

        return null;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var mode = CurrentMode;
        if (mode == NativeImageMode.Discovery)
        {
            await RefreshDevicesAsync();
            ShowResult(true, Loc.Get("L.Imaging.Native.DeviceRefreshed"));
            return;
        }

        var error = Validate();
        if (error is not null)
        {
            ShowResult(false, error);
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        StatusText.Text = Loc.Get("L.Imaging.General.Running");
        var progress = new Progress<string>(UpdateProgress);
        var completed = false;
        try
        {
            switch (mode)
            {
                case NativeImageMode.BuildImageFile:
                {
                    var request = BuildImageRequest()!;
                    await NativeIsoBuilder.BuildAsync(request, progress, _cts.Token);
                    ShowResult(true, Loc.Get("L.Imaging.Native.IsoCreated"));
                    break;
                }
                case NativeImageMode.BuildDevice:
                {
                    var temp = Path.Combine(Path.GetTempPath(), "DeepSeekCHAN", "Burn", Guid.NewGuid().ToString("N") + ".iso");
                    Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                    try
                    {
                        var request = BuildImageRequest()! with { OutputPath = temp };
                        await NativeIsoBuilder.BuildAsync(request, progress, _cts.Token);
                        await WriteImageAsync(temp, progress);
                    }
                    finally
                    {
                        try { File.Delete(temp); } catch { }
                    }

                    ShowResult(true, Loc.Get("L.Imaging.Native.BurnCompleted"));
                    break;
                }
                case NativeImageMode.WriteImage:
                    await WriteImageAsync(ImageSourceBox.Text.Trim(), progress);
                    ShowResult(true, Loc.Get("L.Imaging.Native.BurnCompleted"));
                    break;
                case NativeImageMode.ReadDisc:
                {
                    var volume = EffectiveVolume(SourceDriveBox, SourceManualBox);
                    var output = DestinationBox.Text.Trim();
                    await DiscReadService.ReadToIsoAsync(volume, output, progress, _cts.Token);
                    ShowResult(true, Loc.Get("L.Imaging.Native.IsoCreated"));
                    break;
                }
                case NativeImageMode.VerifyDisc:
                {
                    var volume = EffectiveVolume(SourceDriveBox, SourceManualBox);
                    await DiscReadService.VerifyAsync(volume, ImageSourceBox.Text.Trim(), progress, _cts.Token);
                    ShowResult(true, Loc.Get("L.Imaging.Native.VerifyPassed"));
                    break;
                }
            }

            completed = true;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.Get("L.Imaging.General.Cancelled");
            ShowResult(false, Loc.Get("L.Imaging.General.Cancelled"));
        }
        catch (NativeImagingException ex)
        {
            var message = Loc.Get(ex.Key);
            if (!string.IsNullOrWhiteSpace(ex.Message) && !string.Equals(ex.Message, ex.Key, StringComparison.Ordinal))
            {
                message += " " + ex.Message;
            }

            StatusText.Text = Loc.Get("L.Imaging.General.Failed");
            ShowResult(false, message);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Get("L.Imaging.General.Failed");
            ShowResult(false, ex.Message);
        }
        finally
        {
            if (completed)
            {
                StatusText.Text = Loc.Get("L.Imaging.General.Completed");
            }

            SetBusy(false);
            _cts.Dispose();
            _cts = null;
        }
    }

    private async Task WriteImageAsync(string imagePath, IProgress<string> progress)
    {
        var device = FindDevice(DestinationDriveBox, DestinationManualBox)
            ?? throw new NativeImagingException("L.Imaging.Error.NoDevice");
        var speed = ParseSpeed();
        var copies = ParseCopies();

        if (EraseCheck.IsChecked == true)
        {
            await DiscDeviceService.EraseAsync(device.Id, progress, _cts!.Token);
        }

        await DiscDeviceService.WriteImageAsync(device.Id, imagePath, speed, copies, EjectCheck.IsChecked == true, progress, _cts!.Token);

        if (VerifyCheck.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(device.VolumePath))
            {
                throw new NativeImagingException("L.Imaging.Error.NoMedia");
            }

            await DiscReadService.VerifyAsync(device.VolumePath, imagePath, progress, _cts!.Token);
        }
    }

    private int ParseSpeed()
    {
        var text = SpeedBox.Text.Trim().TrimEnd('x', 'X');
        if (text.Length == 0) return 0;
        if (int.TryParse(text, out var value) && value >= 0) return value;
        throw new NativeImagingException("L.Imaging.Native.InvalidSpeed");
    }

    private int ParseCopies()
    {
        var text = CopiesBox.Text.Trim();
        if (text.Length == 0) return 1;
        if (int.TryParse(text, out var value) && value >= 1) return value;
        throw new NativeImagingException("L.Imaging.Native.InvalidCopies");
    }

    private void UpdateProgress(string value)
    {
        if (value.StartsWith("file:", StringComparison.Ordinal))
        {
            StatusText.Text = Loc.Get("L.Imaging.Native.Status.Adding") + " " + value[5..];
        }
        else if (value.StartsWith("scan:", StringComparison.Ordinal))
        {
            StatusText.Text = string.Format(Loc.Get("L.Imaging.Native.Status.Scanning"), value[5..]);
        }
        else if (value.StartsWith("copy:", StringComparison.Ordinal))
        {
            StatusText.Text = string.Format(Loc.Get("L.Imaging.Native.Status.Copy"), value[5..]);
        }
        else if (value == "image")
        {
            StatusText.Text = Loc.Get("L.Imaging.Native.Status.Image");
        }
        else if (value == "boot")
        {
            StatusText.Text = Loc.Get("L.Imaging.Native.Status.Boot");
        }
        else if (value == "done")
        {
            StatusText.Text = Loc.Get("L.Imaging.Native.Status.Done");
        }
        else if (value == "erase")
        {
            StatusText.Text = Loc.Get("L.Imaging.Native.Status.Erase");
        }
        else if (value == "finalizing")
        {
            StatusText.Text = Loc.Get("L.Imaging.Native.Status.Finalizing");
        }
        else
        {
            StatusText.Text = value;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RunButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        Progress.IsActive = busy;
    }

    private void ShowResult(bool success, string message)
    {
        ResultBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.Title = success ? Loc.Get("L.Common.Success") : Loc.Get("L.Common.Error");
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    private async void AddSourceFile_Click(object sender, RoutedEventArgs e)
    {
        var window = App.Shell;
        if (window is null) return;
        var path = await PickerHelper.PickFileAsync(window, "*");
        if (path is not null) AddSource(path);
    }

    private async void AddSourceFolder_Click(object sender, RoutedEventArgs e)
    {
        var window = App.Shell;
        if (window is null) return;
        var path = await PickerHelper.PickFolderAsync(window);
        if (path is not null) AddSource(path);
    }

    private void AddSource(string path)
    {
        if (!_sources.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            _sources.Add(path);
            UpdateSourceEmptyState();
        }
    }

    private void AddSourcePath_Click(object sender, RoutedEventArgs e)
    {
        var path = SourcePathBox.Text.Trim();
        if (path.Length == 0) return;
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            ShowResult(false, Loc.Get("L.Imaging.General.PathMissing"));
            return;
        }

        AddSource(path);
        SourcePathBox.Text = string.Empty;
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourceList.SelectedIndex < 0 || SourceList.SelectedIndex >= _sources.Count) return;
        _sources.RemoveAt(SourceList.SelectedIndex);
        UpdateSourceEmptyState();
    }

    private void ClearSources_Click(object sender, RoutedEventArgs e)
    {
        _sources.Clear();
        UpdateSourceEmptyState();
    }

    private async void BrowseImageSource_Click(object sender, RoutedEventArgs e)
    {
        var window = App.Shell;
        if (window is null) return;
        var path = await PickerHelper.PickFileAsync(window, "*.iso;*.img");
        if (path is not null) ImageSourceBox.Text = path;
    }

    private async void BrowseDestination_Click(object sender, RoutedEventArgs e)
    {
        var window = App.Shell;
        if (window is null) return;
        var path = await PickerHelper.PickSaveFileAsync(window, "image", ".iso", Loc.Get("L.Imaging.Native.IsoFile"));
        if (path is not null) DestinationBox.Text = path;
    }

    private async void BrowseBootImage_Click(object sender, RoutedEventArgs e)
    {
        var window = App.Shell;
        if (window is null) return;
        var path = await PickerHelper.PickFileAsync(window, "*.bin;*.com;*.efi");
        if (path is not null) BootImageBox.Text = path;
    }

    private async void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDevicesAsync();
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        try { AdminHelper.RestartElevated(); Application.Current.Exit(); }
        catch (Exception ex) { ShowResult(false, ex.Message); }
    }
}