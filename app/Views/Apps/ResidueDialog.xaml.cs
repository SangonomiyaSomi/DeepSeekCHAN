using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Apps;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Apps;

public sealed partial class ResidueDialog : ContentDialog
{
    public ResidueDialog(string appName, IReadOnlyList<ResidueItem> items)
    {
        InitializeComponent();
        Title = Loc.Get("L.Apps.ResidueTitle");
        HintText.Text = string.Format(Loc.Get("L.Apps.ResidueHint"), appName);
        ResidueList.ItemsSource = items;
        PrimaryButtonText = Loc.Get("L.Apps.ResidueDelete");
        CloseButtonText = Loc.Get("L.Common.Cancel");
        _items = items;
    }

    private readonly IReadOnlyList<ResidueItem> _items;

    public IReadOnlyList<ResidueItem> Selected => _items.Where(item => item.IsSelected).ToList();
}
