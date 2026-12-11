using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Drivers;

public sealed partial class DriverRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? HeaderTemplate { get; set; }

    public DataTemplate? RowTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is DriverGroupHeader ? this.HeaderTemplate : this.RowTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => this.SelectTemplateCore(item);
}
