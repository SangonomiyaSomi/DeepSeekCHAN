using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Apps;
using DeepSeekCHAN.Views.Apps;

namespace DeepSeekCHAN.Views;

public sealed partial class AppsPage : Page
{
    private AppsWorkspace? _installed;
    private AppsWorkspace? _updates;
    private AppsWorkspace? _discover;
    private BackupAppsView? _backup;
    private PackageManagersView? _managers;
    private AppsSettingsView? _settings;
    private string _currentTag = "installed";

    private static readonly (string Tag, string TitleKey)[] Pages =
    {
        ("installed", "L.Apps.InstalledTab"),
        ("updates", "L.Apps.UpdatesTab"),
        ("discover", "L.Apps.DiscoverTab"),
        ("backup", "L.Apps.BackupTab"),
        ("managers", "L.Apps.ManagersTab"),
        ("settings", "L.Apps.SettingsTab"),
    };

    public AppsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            BuildSidebarMenu();
            ApplyHiddenState();
            var first = AppsNav.Items.OfType<ListViewItem>()
                .FirstOrDefault(item => item.Visibility == Visibility.Visible && item.Tag is string tag && tag != "more");
            if (first is not null) AppsNav.SelectedItem = first;
            else AppsNav.SelectedItem = MoreItem;
        };
    }

    private void BuildSidebarMenu()
    {
        var flyout = new MenuFlyout();
        var header = new MenuFlyoutItem
        {
            Text = Loc.Get("L.Apps.HidePages"),
            IsEnabled = false,
        };
        flyout.Items.Add(header);
        flyout.Items.Add(new MenuFlyoutSeparator());

        foreach (var (tag, key) in Pages)
        {
            var item = FindItem(tag);
            if (item is null) continue;
            var toggle = new ToggleMenuFlyoutItem
            {
                Text = Loc.Get(key),
                Tag = tag,
                IsChecked = item.Visibility == Visibility.Visible,
            };
            toggle.Click += TogglePage_Click;
            flyout.Items.Add(toggle);
        }
        AppsNav.ContextFlyout = flyout;
    }

    private ListViewItem? FindItem(string tag) => AppsNav.Items.OfType<ListViewItem>()
        .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase));

    private HashSet<string> Hidden => new(AppsSettings.Current.HiddenPages, StringComparer.OrdinalIgnoreCase);

    private void TogglePage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem { Tag: string tag } toggle) return;
        var hidden = AppsSettings.Current.HiddenPages;
        if (toggle.IsChecked)
        {
            hidden.RemoveAll(value => string.Equals(value, tag, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            hidden.RemoveAll(value => string.Equals(value, tag, StringComparison.OrdinalIgnoreCase));
            hidden.Add(tag);
        }
        AppsSettings.Current.Save();
        ApplyHiddenState();
        if (!toggle.IsChecked && string.Equals(_currentTag, tag, StringComparison.OrdinalIgnoreCase))
        {
            var first = FindFirstVisible();
            if (first is not null) AppsNav.SelectedItem = first;
        }
    }

    private ListViewItem? FindFirstVisible() => AppsNav.Items.OfType<ListViewItem>()
        .FirstOrDefault(item => item.Visibility == Visibility.Visible && (item.Tag as string) != "more");

    private void ApplyHiddenState()
    {
        var hidden = Hidden;
        foreach (var (tag, _) in Pages)
            if (FindItem(tag) is { } item) item.Visibility = hidden.Contains(tag) ? Visibility.Collapsed : Visibility.Visible;
        MoreItem.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AppsNav_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (AppsNav.SelectedItem is not ListViewItem item) return;
        if (item.Tag is not string tag || tag.Length == 0) return;
        _currentTag = tag;
        if (tag == "more") { SetContent(BuildMoreView()); return; }
        ShowTag(tag);
    }

    private void ShowTag(string tag)
    {
        switch (tag)
        {
            case "updates":
                _updates ??= CreateWorkspace(AppsWorkspaceMode.Updates);
                SetContent(_updates);
                break;
            case "discover":
                _discover ??= CreateWorkspace(AppsWorkspaceMode.Discover);
                SetContent(_discover);
                break;
            case "backup":
                _backup ??= new BackupAppsView();
                SetContent(_backup);
                break;
            case "managers":
                _managers ??= new PackageManagersView();
                SetContent(_managers);
                break;
            case "settings":
                _settings ??= new AppsSettingsView();
                SetContent(_settings);
                break;
            default:
                _installed ??= CreateWorkspace(AppsWorkspaceMode.Installed);
                SetContent(_installed);
                break;
        }
    }

    private FrameworkElement BuildMoreView()
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = Loc.Get("L.Apps.MoreTab"), Style = (Style)Application.Current.Resources["PageTitleText"] });
        panel.Children.Add(new TextBlock { Text = Loc.Get("L.Apps.MoreHint"), Style = (Style)Application.Current.Resources["PageSubtitleText"], TextWrapping = TextWrapping.Wrap });

        var hidden = Pages.Where(page => Hidden.Contains(page.Tag)).ToArray();
        if (hidden.Length == 0)
        {
            panel.Children.Add(new TextBlock { Text = Loc.Get("L.Apps.MoreEmpty"), Style = (Style)Application.Current.Resources["EmptyStateText"], Margin = new Thickness(0, 24, 0, 0) });
            return panel;
        }

        foreach (var (tag, key) in hidden)
        {
            var button = new Button
            {
                Content = Loc.Get(key),
                Tag = tag,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 0),
            };
            button.Click += (_, _) => OpenHiddenPage(tag);
            panel.Children.Add(button);
        }
        return panel;
    }

    private void OpenHiddenPage(string tag)
    {
        AppsSettings.Current.HiddenPages.RemoveAll(value => string.Equals(value, tag, StringComparison.OrdinalIgnoreCase));
        AppsSettings.Current.Save();
        ApplyHiddenState();
        if (FindItem(tag) is { } item) AppsNav.SelectedItem = item;
    }

    private static AppsWorkspace CreateWorkspace(AppsWorkspaceMode mode)
    {
        var view = new AppsWorkspace
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        view.Configure(mode);
        return view;
    }

    private void SetContent(FrameworkElement view)
    {
        if (ContentHost.Children.Count == 1 && ReferenceEquals(ContentHost.Children[0], view)) return;
        ContentHost.Children.Clear();
        ContentHost.Children.Add(view);
    }
}