using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.RegistryTools;

public sealed partial class RegistrySettingsDialog : ContentDialog
{
    private readonly ObservableCollection<RegistryCategoryRow> _categories = new();
    public RegistrySettings Result { get; }

    public RegistrySettingsDialog(RegistrySettings settings, IReadOnlyList<RegistryCategoryRow> categories)
    {
        InitializeComponent();
        Title = Loc.Get("L.Registry.Settings.Title");
        PrimaryButtonText = Loc.Get("L.Common.Save");
        CloseButtonText = Loc.Get("L.Common.Cancel");
        Result = Clone(settings);
        BackupSwitch.IsOn = settings.BackupBeforeClean;
        RestoreSwitch.IsOn = settings.CreateRestorePoint;
        ExclusionBox.Text = string.Join(Environment.NewLine, settings.Exclusions);
        AddScope("AllUsers", Loc.Get("L.Registry.Settings.ScopeAll"));
        AddScope("CurrentUser", Loc.Get("L.Registry.Settings.ScopeCurrent"));
        ScopeBox.SelectedIndex = settings.UserScope.Equals("CurrentUser", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var selected = settings.ScanCategories;
        foreach (var category in categories)
        {
            _categories.Add(new RegistryCategoryRow
            {
                Key = category.Key,
                Label = category.Label,
                Description = category.Description,
                RecommendedOnly = category.RecommendedOnly,
                IsChecked = selected.Count == 0 || selected.Contains(category.Key, StringComparer.OrdinalIgnoreCase),
            });
        }
        CategoryList.ItemsSource = _categories;
    }

    private void AddScope(string tag, string text)
        => ScopeBox.Items.Add(new ComboBoxItem { Content = text, Tag = tag });

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        Result.BackupBeforeClean = BackupSwitch.IsOn;
        Result.CreateRestorePoint = RestoreSwitch.IsOn;
        Result.UserScope = (ScopeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "AllUsers";
        Result.Exclusions = ExclusionBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Result.ScanCategories = _categories.Where(c => c.IsChecked).Select(c => c.Key).ToList();
        Result.Save();
    }

    private static RegistrySettings Clone(RegistrySettings source) => new()
    {
        BackupBeforeClean = source.BackupBeforeClean,
        CreateRestorePoint = source.CreateRestorePoint,
        UserScope = source.UserScope,
        Exclusions = source.Exclusions.ToList(),
        ScanCategories = source.ScanCategories.ToList(),
    };
}