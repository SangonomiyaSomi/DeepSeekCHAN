using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Deploy;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class DeployPage : Page
{
    private readonly ObservableCollection<string> _commands = new();

    public DeployPage()
    {
        InitializeComponent();
        CommandList.ItemsSource = _commands;
        foreach (var stage in FirstBootService.Stages) StageBox.Items.Add(stage.Display);
        StageBox.SelectedIndex = 0;
        OnlinePathText.Text = FileAssociationService.OnlineXmlPath;
        UpdateOfflineState();
        LoadCommands();
    }

    private string CurrentStage => FirstBootService.Stages[Math.Max(0, StageBox.SelectedIndex)].Stage;

    private void LoadCommands()
    {
        _commands.Clear();
        try
        {
            foreach (var command in FirstBootService.Read(CurrentStage)) _commands.Add(command);
            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void Stage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (StageBox.SelectedIndex >= 0) LoadCommands();
    }

    private void OfflineRoot_TextChanged(object sender, TextChangedEventArgs e) => UpdateOfflineState();

    private void UpdateOfflineState()
    {
        var root = OfflineRootBox.Text.Trim();
        var valid = FileAssociationService.IsValidImageRoot(root);
        ImportOfflineButton.IsEnabled = valid;
        ExportOfflineButton.IsEnabled = valid;
        DeleteOfflineButton.IsEnabled = valid;
        OfflinePathText.Text = root.Length == 0
            ? string.Empty
            : string.Format(Loc.Get("L.Deploy.OfflinePath"), FileAssociationService.OfflineXmlPath(root));
    }

    private async void BrowseOfflineRoot_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is not { } window) return;
        var folder = await PickerHelper.PickFolderAsync(window);
        if (folder is null) return;
        OfflineRootBox.Text = folder;
    }

    private async void ImportOffline_Click(object sender, RoutedEventArgs e) =>
        await ImportAsync(true);

    private async void ImportOnline_Click(object sender, RoutedEventArgs e) =>
        await ImportAsync(false);

    private async Task ImportAsync(bool offline)
    {
        if (App.Shell is not { } window) return;
        var root = OfflineRootBox.Text.Trim();
        if (offline && !FileAssociationService.IsValidImageRoot(root))
        {
            ShowAssocResult(false, Loc.Get("L.Deploy.Error.RootInvalid"));
            return;
        }

        var source = await PickerHelper.PickFileAsync(window, "*.xml");
        if (source is null) return;

        var target = offline ? FileAssociationService.OfflineXmlPath(root) : FileAssociationService.OnlineXmlPath;
        if (File.Exists(target) && !await ConfirmAsync(Loc.Get("L.Deploy.ImportTitle"), Loc.Get("L.Deploy.OverwriteConfirm"))) return;

        try
        {
            var path = offline
                ? await FileAssociationService.ImportOfflineAsync(root, source)
                : await FileAssociationService.ImportOnlineAsync(source);
            ShowAssocResult(true, string.Format(Loc.Get("L.Deploy.ImportSuccess"), path));
        }
        catch (DeployException ex)
        {
            ShowAssocResult(false, FormatError(ex));
        }
        catch (Exception ex)
        {
            ShowAssocResult(false, ex.Message);
        }
    }

    private async void ExportOffline_Click(object sender, RoutedEventArgs e) =>
        await ExportAsync(true);

    private async void ExportOnline_Click(object sender, RoutedEventArgs e) =>
        await ExportAsync(false);

    private async Task ExportAsync(bool offline)
    {
        if (App.Shell is not { } window) return;
        var root = OfflineRootBox.Text.Trim();
        if (offline && !FileAssociationService.IsValidImageRoot(root))
        {
            ShowAssocResult(false, Loc.Get("L.Deploy.Error.RootInvalid"));
            return;
        }

        var source = offline ? FileAssociationService.OfflineXmlPath(root) : FileAssociationService.OnlineXmlPath;
        if (!File.Exists(source))
        {
            ShowAssocResult(false, Loc.Get("L.Deploy.Error.SourceMissing"));
            return;
        }

        var destination = await PickerHelper.PickSaveFileAsync(window, "OEMDefaultAssociations.xml", ".xml", "XML");
        if (destination is null) return;

        try
        {
            var path = offline
                ? await FileAssociationService.ExportOfflineAsync(root, destination)
                : await FileAssociationService.ExportOnlineAsync(destination);
            ShowAssocResult(true, string.Format(Loc.Get("L.Deploy.ExportSuccess"), path));
        }
        catch (DeployException ex)
        {
            ShowAssocResult(false, FormatError(ex));
        }
        catch (Exception ex)
        {
            ShowAssocResult(false, ex.Message);
        }
    }

    private async void DeleteOffline_Click(object sender, RoutedEventArgs e)
    {
        var root = OfflineRootBox.Text.Trim();
        if (!FileAssociationService.IsValidImageRoot(root))
        {
            ShowAssocResult(false, Loc.Get("L.Deploy.Error.RootInvalid"));
            return;
        }

        var path = FileAssociationService.OfflineXmlPath(root);
        if (!File.Exists(path))
        {
            ShowAssocResult(false, Loc.Get("L.Deploy.DeleteMissing"));
            return;
        }

        if (!await ConfirmAsync(Loc.Get("L.Deploy.DeleteTitle"), string.Format(Loc.Get("L.Deploy.DeleteConfirm"), path))) return;
        await DeleteAsync(root, true);
    }

    private async void ResetOnline_Click(object sender, RoutedEventArgs e)
    {
        var path = FileAssociationService.OnlineXmlPath;
        if (!File.Exists(path))
        {
            ShowAssocResult(false, Loc.Get("L.Deploy.DeleteMissing"));
            return;
        }

        if (!await ConfirmAsync(Loc.Get("L.Deploy.ResetTitle"), Loc.Get("L.Deploy.ResetConfirm"))) return;
        await DeleteAsync(null, false);
    }

    private async Task DeleteAsync(string? root, bool offline)
    {
        try
        {
            var deleted = offline
                ? await FileAssociationService.DeleteOfflineAsync(root!)
                : await FileAssociationService.DeleteOnlineAsync();
            ShowAssocResult(true, Loc.Get(deleted ? "L.Deploy.DeleteSuccess" : "L.Deploy.DeleteMissing"));
        }
        catch (DeployException ex)
        {
            ShowAssocResult(false, FormatError(ex));
        }
        catch (Exception ex)
        {
            ShowAssocResult(false, ex.Message);
        }
    }

    private void ShowAssocResult(bool success, string message)
    {
        AssocBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        AssocBar.Title = success ? Loc.Get("L.Common.Success") : Loc.Get("L.Common.Error");
        AssocBar.Message = message;
        AssocBar.IsOpen = true;
    }

    private static string FormatError(DeployException ex)
    {
        var message = Loc.Get(ex.Key);
        return string.IsNullOrWhiteSpace(ex.Detail) ? message : $"{message} {ex.Detail}";
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var text = CommandInput.Text.Trim();
        if (text.Length == 0) return;
        _commands.Add(text);
        CommandInput.Text = "";
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        var index = CommandList.SelectedIndex;
        if (index <= 0) return;
        (_commands[index - 1], _commands[index]) = (_commands[index], _commands[index - 1]);
        CommandList.SelectedIndex = index - 1;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var index = CommandList.SelectedIndex;
        if (index < 0) return;
        _commands.RemoveAt(index);
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => LoadCommands();

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            FirstBootService.Write(CurrentStage, _commands);
            StatusText.Text = Loc.Get("L.Deploy.Saved");
        }
        catch (Exception ex)
        {
            await ShowDialog(Loc.Get("L.Common.Error"), ex.Message);
        }
    }

    private async Task ShowDialog(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Loc.Get("L.Common.Confirm"),
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }
}