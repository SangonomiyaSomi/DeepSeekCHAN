using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class UpdatesPage : Page
{
    private readonly ObservableCollection<WindowsUpdatePackage> _rows = new();

    public UpdatesPage()
    {
        InitializeComponent();
        UpdateList.ItemsSource = _rows;
        UpdateList.SelectionChanged += (_, _) =>
            UninstallButton.IsEnabled = UpdateList.SelectedItems.Count > 0;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        StatusText.Text = Loc.Get("L.Common.Loading");
        UninstallButton.IsEnabled = false;
        try
        {
            var packages = await WindowsUpdateService.EnumerateAsync();
            _rows.Clear();
            foreach (var package in packages) _rows.Add(package);
            CountText.Text = string.Format(Loc.Get("L.Updates.Count"), _rows.Count);
            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var selected = UpdateList.SelectedItems.OfType<WindowsUpdatePackage>().ToList();
        if (selected.Count == 0) return;

        var confirm = new ContentDialog
        {
            Title = Loc.Get("L.Updates.Title"),
            Content = Loc.Get("L.Updates.UninstallConfirm") + "\n" + string.Join("\n", selected.Take(5).Select(p => p.PackageName)),
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        UninstallButton.IsEnabled = false;
        StatusText.Text = Loc.Get("L.Common.Working");
        try
        {
            foreach (var package in selected)
            {
                var result = await WindowsUpdateService.UninstallAsync(package.PackageName);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException(result.Error.Trim());
            }
            StatusText.Text = Loc.Get("L.Updates.Uninstalled");
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }
}