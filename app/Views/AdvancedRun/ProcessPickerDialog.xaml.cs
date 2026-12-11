using System.Diagnostics;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DeepSeekCHAN.Views.AdvancedRun;

public sealed partial class ProcessPickerDialog : ContentDialog
{
    private readonly List<ProcessEntry> _all = new();

    public ProcessEntry? SelectedProcess { get; private set; }

    public ProcessPickerDialog()
    {
        InitializeComponent();
        Title = Loc.Get("L.AdvancedRun.SelectProcessTitle");
        PrimaryButtonText = Loc.Get("L.Common.Confirm");
        CloseButtonText = Loc.Get("L.Common.Cancel");
        SearchBox.PlaceholderText = Loc.Get("L.AdvancedRun.ProcessSearchPlaceholder");
        EmptyText.Text = Loc.Get("L.AdvancedRun.NoProcess");
        IsPrimaryButtonEnabled = false;
        LoadProcesses();
    }

    private void LoadProcesses()
    {
        var currentId = Environment.ProcessId;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == currentId) continue;
                string path = "";
                try { path = process.MainModule?.FileName ?? ""; } catch { }
                _all.Add(new ProcessEntry(process.Id, process.ProcessName, path));
            }
            catch
            {
                // 某些受保护进程连 ID/名称都可能不可读，直接跳过。
            }
            finally
            {
                process.Dispose();
            }
        }

        _all.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _all
            : _all.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Id.ToString().Contains(query, StringComparison.Ordinal) ||
                p.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        ProcessList.ItemsSource = filtered;
        var empty = filtered.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ProcessList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        IsPrimaryButtonEnabled = ProcessList.SelectedItem is ProcessEntry;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => IsPrimaryButtonEnabled = ProcessList.SelectedItem is ProcessEntry;

    private void ProcessList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not ProcessEntry entry) return;
        SelectedProcess = entry;
        Hide();
    }

    private void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (ProcessList.SelectedItem is ProcessEntry entry) SelectedProcess = entry;
        else args.Cancel = true;
    }
}
