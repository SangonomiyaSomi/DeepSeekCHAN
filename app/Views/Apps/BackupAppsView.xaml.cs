using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Apps;

namespace DeepSeekCHAN.Views.Apps;

public sealed partial class BackupAppsView : UserControl
{
    private bool _busy;

    public BackupAppsView() { InitializeComponent(); }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (App.Shell is null) return;
        var path = await PickerHelper.PickSaveFileAsync(App.Shell, "apps-backup.json", ".json", "JSON");
        if (path is null) return;
        SetBusy(true);
        try
        {
            var apps = await AppsEngine.GetInstalledAsync();
            var count = AppBackupService.Export(apps, path);
            Show(true, string.Format(Loc.Get("L.Apps.BackupExported"), count));
        }
        catch (Exception ex) { Show(false, ex.Message); }
        finally { SetBusy(false); }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFileAsync(App.Shell, "*.json");
        if (path is null) return;
        IReadOnlyList<AppBackupEntry> entries;
        try { entries = AppBackupService.Read(path); }
        catch (Exception ex) { Show(false, ex.Message); return; }
        if (entries.Count == 0) { Show(false, Loc.Get("L.Apps.BackupNoApps")); return; }

        SetBusy(true);
        var success = 0;
        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                StatusText.Text = string.Format(Loc.Get("L.Apps.WorkingApp"), entries[i].Name, i + 1, entries.Count);
                var result = await AppsEngine.InstallBackupAsync(entries[i]);
                if (result.Success) success++;
            }
            Show(success == entries.Count, string.Format(Loc.Get("L.Apps.BackupImported"), success, entries.Count));
        }
        catch (Exception ex) { Show(false, ex.Message); }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyRing.IsActive = busy;
        ExportButton.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy;
    }

    private void Show(bool success, string message)
    {
        StatusText.Text = message;
        ResultBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }
}
