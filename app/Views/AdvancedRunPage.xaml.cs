using System.Globalization;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.AdvancedRun;
using DeepSeekCHAN.Views.AdvancedRun;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace DeepSeekCHAN.Views;

public sealed partial class AdvancedRunPage : Page
{
    private AdvancedRunOptions _options = new();
    private bool _initialized;
    private bool _running;

    public AdvancedRunPage()
    {
        InitializeComponent();
        BuildOptionLists();
        ApplyOptions(AdvancedRunStore.Load());
        _initialized = true;
        UpdateModeUi();
        UpdateIdentityUi();
        UpdateToggleUi();
        UpdateEnvUi();
        StatusText.Text = Loc.Get("L.Common.Ready");
        Unloaded += (_, _) => SaveState();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        SaveState();
    }

    private static void Fill(ComboBox box, AdvancedRunOption[] options)
    {
        box.Items.Clear();
        foreach (var option in options) box.Items.Add(Loc.Get(option.Key));
    }

    private void BuildOptionLists()
    {
        Fill(RunModeBox, AdvancedRunCatalog.RunModes);
        Fill(CommandWindowBox, AdvancedRunCatalog.CommandWindowModes);
        Fill(RunAsBox, AdvancedRunCatalog.RunAsModes);
        Fill(PriorityBox, AdvancedRunCatalog.Priorities);
        Fill(WindowStateBox, AdvancedRunCatalog.WindowStates);
        Fill(CompatModeBox, AdvancedRunCatalog.OsCompatModes);
        Fill(ColorModeBox, AdvancedRunCatalog.ColorModes);
        Fill(HighDpiBox, AdvancedRunCatalog.HighDpiModes);
        Fill(EnvModeBox, AdvancedRunCatalog.EnvironmentModes);
    }

    private static void SelectValue(ComboBox box, int value, AdvancedRunOption[] options)
        => box.SelectedIndex = AdvancedRunCatalog.IndexOf(options, value);

    private static int SelectedValue(ComboBox box, AdvancedRunOption[] options)
        => AdvancedRunCatalog.ValueAt(options, box.SelectedIndex);

    private void ApplyOptions(AdvancedRunOptions options)
    {
        _options = options;

        SelectValue(RunModeBox, options.RunMode, AdvancedRunCatalog.RunModes);
        SelectValue(CommandWindowBox, options.CommandWindowMode, AdvancedRunCatalog.CommandWindowModes);
        SelectValue(RunAsBox, options.RunAs, AdvancedRunCatalog.RunAsModes);
        SelectValue(PriorityBox, options.PriorityClass, AdvancedRunCatalog.Priorities);
        SelectValue(WindowStateBox, options.WindowState, AdvancedRunCatalog.WindowStates);
        SelectValue(CompatModeBox, options.OsCompatMode, AdvancedRunCatalog.OsCompatModes);
        SelectValue(ColorModeBox, options.CompatColors, AdvancedRunCatalog.ColorModes);
        SelectValue(HighDpiBox, options.CompatHighDpi, AdvancedRunCatalog.HighDpiModes);
        SelectValue(EnvModeBox, options.EnvironmentVariablesMode, AdvancedRunCatalog.EnvironmentModes);

        ProgramBox.Text = options.Program;
        CommandBox.Text = options.CommandLine;
        StartDirectoryBox.Text = options.StartDirectory;
        ShellActionBox.Text = options.ShellExecuteAction;
        ProcessBox.Text = options.RunAsProcessName;
        CredentialUserBox.Text = options.RunAsUserName;
        OtherUserBox.Text = options.RunAsUserName;
        CredentialDomainBox.Text = options.RunAsDomain;
        CredentialPasswordBox.Password = ""; // 配置文件与设置都不保存密码
        ComputerBox.Text = options.ComputerName;

        PositionCheck.IsChecked = options.UseWindowPosition;
        PositionBox.Text = options.WindowPosition;
        SizeCheck.IsChecked = options.UseWindowSize;
        SizeBox.Text = options.WindowSize;
        AffinityCheck.IsChecked = options.UseAffinityMask;
        AffinityBox.Text = options.AffinityMask;
        SearchPathCheck.IsChecked = options.UseSearchPath;
        ParseVarsCheck.IsChecked = options.ParseVarCommandLine;
        WaitProcessCheck.IsChecked = options.WaitProcess;
        RemoteCheck.IsChecked = options.RunFromService;
        ThemeCheck.IsChecked = options.CompatDisableVisualThemes;
        DesktopCompCheck.IsChecked = options.CompatDisableDesktopComp;
        Compat640Check.IsChecked = options.Compat640480;
        FullScreenOptCheck.IsChecked = options.CompatDisableFullScreenOpt;

        EnvBox.Text = string.Join("\r\n", options.EnvironmentVariables ?? new List<string>());
    }

    private AdvancedRunOptions CaptureOptions()
    {
        var runAs = SelectedValue(RunAsBox, AdvancedRunCatalog.RunAsModes);

        return new AdvancedRunOptions
        {
            RunMode = SelectedValue(RunModeBox, AdvancedRunCatalog.RunModes),
            Program = ProgramBox.Text.Trim(),
            CommandLine = CommandBox.Text,
            StartDirectory = StartDirectoryBox.Text.Trim(),
            ShellExecuteAction = ShellActionBox.Text.Trim(),
            CommandWindowMode = SelectedValue(CommandWindowBox, AdvancedRunCatalog.CommandWindowModes),
            UseSearchPath = SearchPathCheck.IsChecked == true,
            ParseVarCommandLine = ParseVarsCheck.IsChecked == true,

            RunAs = runAs,
            RunAsProcessName = ProcessBox.Text.Trim(),
            RunAsUserName = runAs switch
            {
                7 => CredentialUserBox.Text.Trim(),
                9 => OtherUserBox.Text.Trim(),
                _ => "",
            },
            RunAsDomain = runAs == 7 ? CredentialDomainBox.Text.Trim() : "",
            RunAsPassword = runAs == 7 ? CredentialPasswordBox.Password : "",

            PriorityClass = SelectedValue(PriorityBox, AdvancedRunCatalog.Priorities),
            WindowState = SelectedValue(WindowStateBox, AdvancedRunCatalog.WindowStates),
            UseWindowPosition = PositionCheck.IsChecked == true,
            WindowPosition = PositionBox.Text.Trim(),
            UseWindowSize = SizeCheck.IsChecked == true,
            WindowSize = SizeBox.Text.Trim(),
            UseAffinityMask = AffinityCheck.IsChecked == true,
            AffinityMask = AffinityBox.Text.Trim(),
            WaitProcess = WaitProcessCheck.IsChecked == true,

            RunFromService = RemoteCheck.IsChecked == true,
            ComputerName = ComputerBox.Text.Trim(),

            OsCompatMode = SelectedValue(CompatModeBox, AdvancedRunCatalog.OsCompatModes),
            CompatDisableVisualThemes = ThemeCheck.IsChecked == true,
            CompatDisableDesktopComp = DesktopCompCheck.IsChecked == true,
            Compat640480 = Compat640Check.IsChecked == true,
            CompatDisableFullScreenOpt = FullScreenOptCheck.IsChecked == true,
            CompatHighDpi = SelectedValue(HighDpiBox, AdvancedRunCatalog.HighDpiModes),
            CompatColors = SelectedValue(ColorModeBox, AdvancedRunCatalog.ColorModes),

            EnvironmentVariablesMode = SelectedValue(EnvModeBox, AdvancedRunCatalog.EnvironmentModes),
            EnvironmentVariables = EnvBox.Text
                .Replace("\r\n", "\n")
                .Split('\n')
                .Select(line => line.TrimEnd())
                .Where(line => line.Length > 0)
                .ToList(),
        };
    }

    private void SaveState()
    {
        if (!_initialized) return;
        try { AdvancedRunStore.Save(CaptureOptions()); } catch { }
    }

    private void UpdateModeUi()
    {
        var mode = SelectedValue(RunModeBox, AdvancedRunCatalog.RunModes);
        var isExe = mode == 1;

        ExeRow.Visibility = isExe ? Visibility.Visible : Visibility.Collapsed;
        CommandRow.Visibility = isExe ? Visibility.Collapsed : Visibility.Visible;
        ShellActionPanel.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;

        var showCommandWindow = mode is 3 or 4 or 5;
        CommandWindowBox.Visibility = showCommandWindow ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(RunModeBox, showCommandWindow ? 1 : 2);

        CommandLabel.Text = Loc.Get(mode switch
        {
            2 => "L.AdvancedRun.Target.Shell",
            3 => "L.AdvancedRun.Target.Cmd",
            4 => "L.AdvancedRun.Target.PowerShell",
            5 => "L.AdvancedRun.Target.PowerShellScript",
            _ => "L.AdvancedRun.Target.Exe",
        });
        CommandBox.PlaceholderText = Loc.Get(mode switch
        {
            2 => "L.AdvancedRun.Placeholder.Shell",
            3 => "L.AdvancedRun.Placeholder.Cmd",
            4 => "L.AdvancedRun.Placeholder.PowerShell",
            5 => "L.AdvancedRun.Placeholder.PowerShellScript",
            _ => "L.AdvancedRun.Placeholder.Exe",
        });
        CommandHint.Text = mode switch
        {
            2 => Loc.Get("L.AdvancedRun.ShellHint"),
            5 => Loc.Get("L.AdvancedRun.ScriptHint"),
            _ => "",
        };

        CommandBrowseButton.Visibility = mode is 2 or 5 ? Visibility.Visible : Visibility.Collapsed;
        CommandBrowseButton.Content = Loc.Get(mode == 2 ? "L.AdvancedRun.BrowseFile" : "L.Common.Browse");
        CommandBrowseFolderButton.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateIdentityUi()
    {
        var runAs = SelectedValue(RunAsBox, AdvancedRunCatalog.RunAsModes);
        var needsProcess = runAs is 5 or 6;
        var needsCredentials = runAs == 7;
        var needsOtherUser = runAs == 9;

        ProcessPanel.Visibility = needsProcess ? Visibility.Visible : Visibility.Collapsed;
        CredentialPanel.Visibility = needsCredentials ? Visibility.Visible : Visibility.Collapsed;
        PasswordHint.Visibility = needsCredentials ? Visibility.Visible : Visibility.Collapsed;
        OtherUserPanel.Visibility = needsOtherUser ? Visibility.Visible : Visibility.Collapsed;
        ProcessHint.Text = runAs == 6 ? Loc.Get("L.AdvancedRun.ProcessChildHint") : "";
    }

    private void UpdateToggleUi()
    {
        PositionBox.IsEnabled = PositionCheck.IsChecked == true;
        SizeBox.IsEnabled = SizeCheck.IsChecked == true;
        AffinityBox.IsEnabled = AffinityCheck.IsChecked == true;
        ComputerBox.IsEnabled = RemoteCheck.IsChecked == true;
    }

    private void UpdateEnvUi()
    {
        var editable = SelectedValue(EnvModeBox, AdvancedRunCatalog.EnvironmentModes) != 1;
        EnvBox.IsEnabled = editable;
        FillEnvButton.IsEnabled = editable;
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) UpdateModeUi();
    }

    private void RunAs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) UpdateIdentityUi();
    }

    private void EnvMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) UpdateEnvUi();
    }

    private void Position_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized) UpdateToggleUi();
    }

    private void Size_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized) UpdateToggleUi();
    }

    private void Affinity_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized) UpdateToggleUi();
    }

    private void Remote_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized) UpdateToggleUi();
    }

    private async void BrowseProgram_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFileAsync(App.Shell, ".exe");
        if (!string.IsNullOrEmpty(path)) ProgramBox.Text = path;
    }

    private async void BrowseCommand_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var mode = SelectedValue(RunModeBox, AdvancedRunCatalog.RunModes);
        var path = await PickerHelper.PickFileAsync(App.Shell, mode == 5 ? ".ps1" : "*");
        if (!string.IsNullOrEmpty(path)) CommandBox.Text = path;
    }

    private async void BrowseCommandFolder_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFolderAsync(App.Shell);
        if (!string.IsNullOrEmpty(path)) CommandBox.Text = path;
    }

    private async void BrowseWorkDir_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFolderAsync(App.Shell);
        if (!string.IsNullOrEmpty(path)) StartDirectoryBox.Text = path;
    }

    private async void PickProcess_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ProcessPickerDialog { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        if (dialog.SelectedProcess is { } process)
            ProcessBox.Text = process.Id.ToString(CultureInfo.InvariantCulture);
    }

    private void FillEnvironment_Click(object sender, RoutedEventArgs e)
    {
        var values = Environment.GetEnvironmentVariables();
        var lines = values.Keys.Cast<string>()
            .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
            .Select(key => (key + "=" + values[key]).Replace("\r", " ").Replace("\n", " "));
        EnvBox.Text = string.Join("\r\n", lines);
    }

    private async void LoadConfig_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFileAsync(App.Shell, ".cfg");
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            ApplyOptions(AdvancedRunConfigFile.Load(path));
            AdvancedRunStore.Save(CaptureOptions());
            ShowStatus(InfoBarSeverity.Success, string.Format(
                Loc.Get("L.AdvancedRun.ConfigLoaded"), Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, string.Format(
                Loc.Get("L.AdvancedRun.ConfigLoadFailed"), ex.Message));
        }
    }

    private async void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickSaveFileAsync(
            App.Shell, "AdvancedRun", ".cfg", Loc.Get("L.AdvancedRun.ConfigFilter"));
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var options = CaptureOptions();
            AdvancedRunConfigFile.Save(path, options);
            AdvancedRunStore.Save(options);

            var message = string.Format(Loc.Get("L.AdvancedRun.ConfigSaved"), Path.GetFileName(path));
            if (options.RunAs == 7) message += " " + Loc.Get("L.AdvancedRun.ConfigSaveNote");
            ShowStatus(InfoBarSeverity.Success, message);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, string.Format(
                Loc.Get("L.AdvancedRun.ConfigSaveFailed"), ex.Message));
        }
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;

        var options = CaptureOptions();
        var issues = AdvancedRunValidator.Validate(options);
        if (issues.Count > 0)
        {
            var issue = issues[0];
            var message = issue.Args.Length == 0
                ? Loc.Get(issue.Key)
                : string.Format(Loc.Get(issue.Key), issue.Args);
            ShowStatus(InfoBarSeverity.Warning, message);
            return;
        }

        _running = true;
        SetBusy(true);

        try
        {
            AdvancedRunStore.Save(options);
            var result = await AdvancedRunLauncher.LaunchAsync(options);

            if (!result.Started)
            {
                ShowStatus(InfoBarSeverity.Error,
                    result.Error ?? Loc.Get("L.AdvancedRun.Validation.LaunchFailed"));
                return;
            }

            if (options.WaitProcess)
            {
                var code = result.ExitCode ?? 0;
                ShowStatus(code == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                    string.Format(Loc.Get("L.AdvancedRun.RunFinished"), code));
            }
            else if (result.ExitCode is int exitCode && exitCode != 0)
            {
                ShowStatus(InfoBarSeverity.Error,
                    string.Format(Loc.Get("L.AdvancedRun.RunFailedCode"), exitCode));
            }
            else
            {
                ShowStatus(InfoBarSeverity.Success,
                    string.Format(Loc.Get("L.AdvancedRun.RunStarted"), DescribeTarget(options)));
            }
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error,
                string.Format(Loc.Get("L.AdvancedRun.RunError"), ex.Message));
        }
        finally
        {
            _running = false;
            SetBusy(false);
        }
    }

    private static string DescribeTarget(AdvancedRunOptions options)
    {
        var target = options.DescribeTarget();
        if (string.IsNullOrWhiteSpace(target)) return Loc.Get("L.AdvancedRun.Launch");
        return target.Length > 80 ? target[..77] + "…" : target;
    }

    private void SetBusy(bool busy)
    {
        RunButton.IsEnabled = !busy;
        LoadConfigButton.IsEnabled = !busy;
        SaveConfigButton.IsEnabled = !busy;
        RunProgress.IsActive = busy;
        RunProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = busy ? Loc.Get("L.AdvancedRun.Running") : Loc.Get("L.Common.Ready");
    }

    private void ShowStatus(InfoBarSeverity severity, string message)
    {
        StatusBar.Severity = severity;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }
}
