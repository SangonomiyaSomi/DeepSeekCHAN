using System.Diagnostics;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class SettingsPage : Page
{
    private static readonly (string Label, string Url)[] AboutLinks =
    [
        ("Dism++", "https://github.com/Chuyu-Team/Dism-Multi-language"),
        ("WRC", "https://www.wisecleaner.com/download.html"),
        ("DSE", "https://github.com/lostindark/DriverStoreExplorer"),
        ("UniGetUI", "https://github.com/marticliment/UniGetUI"),
        ("ImgBurn", "https://www.imgburn.com/"),
        ("AdvancedRun", "https://www.nirsoft.net/utils/advanced_run.html"),
    ];

    /// <summary>可作为默认起始页的导航项（设置页自身除外）。</summary>
    private static readonly (string Tag, string LabelKey)[] StartPages =
    [
        ("home", "L.Nav.Home"),
        ("hardware", "L.Nav.Hardware"),
        ("defrag", "L.Nav.Defrag"),
        ("cleanup", "L.Nav.Cleanup"),
        ("registry", "L.Nav.Registry"),
        ("drivers", "L.Nav.Drivers"),
        ("apps", "L.Nav.Apps"),
        ("features", "L.Nav.Features"),
        ("updates", "L.Nav.Updates"),
        ("powerplans", "L.Nav.PowerPlans"),
        ("deploy", "L.Nav.Deploy"),
        ("iso", "L.Nav.Iso"),
        ("advancedrun", "L.Nav.AdvancedRun"),
    ];

    public SettingsPage()
    {
        InitializeComponent();
        LanguageBox.SelectedIndex = App.Settings.Language == "en" ? 1 : 0;
        BuildStartPageList();
        AboutIntroText.Text = Loc.Get("L.Settings.AboutIntro");
        AboutNoticeText.Text = Loc.Get("L.Settings.AboutNotice");
        BuildAboutLinks();
    }

    private void BuildStartPageList()
    {
        var selected = 0;
        for (var i = 0; i < StartPages.Length; i++)
        {
            var (tag, labelKey) = StartPages[i];
            StartPageBox.Items.Add(new ComboBoxItem { Content = Loc.Get(labelKey), Tag = tag });
            if (string.Equals(tag, App.Settings.StartPage, StringComparison.OrdinalIgnoreCase)) selected = i;
        }
        StartPageBox.SelectedIndex = selected;
    }

    private void BuildAboutLinks()
    {
        foreach (var (label, url) in AboutLinks)
        {
            var link = new HyperlinkButton
            {
                Content = label + "  " + url,
                Tag = url,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            link.Click += AboutLink_Click;

            if (label == "DSE")
            {
                var note = new TextBlock
                {
                    Text = Loc.Get("L.Settings.AboutDse"),
                    Style = (Style)Application.Current.Resources["QuietText"],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(link);
                row.Children.Add(note);
                AboutLinksPanel.Children.Add(row);
            }
            else
            {
                AboutLinksPanel.Children.Add(link);
            }
        }
    }

    private void AboutLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not HyperlinkButton { Tag: string url }) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var language = LanguageBox.SelectedIndex == 1 ? "en" : "zh-Hans";
        var languageChanged = language != App.Settings.Language;

        if (StartPageBox.SelectedItem is ComboBoxItem { Tag: string startTag })
        {
            App.Settings.StartPage = startTag;
        }

        App.Settings.Language = language;
        App.Settings.Save();

        if (languageChanged)
        {
            Loc.Load(language);
            App.ReloadShell();
        }
        else
        {
            StatusText.Text = Loc.Get("L.Settings.Saved");
        }
    }
}