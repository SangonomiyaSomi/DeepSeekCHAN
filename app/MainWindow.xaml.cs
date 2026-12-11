using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Defrag;
using DeepSeekCHAN.Views;
using DeepSeekCHAN.Views.Power;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace DeepSeekCHAN;

public sealed partial class MainWindow : Window
{
    private AppWindow? appWindow;
    private OverlappedPresenter? presenter;
    private bool _allowClose;
    private bool _closeDialogOpen;

    public MainWindow()
    {
        InitializeComponent();
        Services.UiThread.Queue = DispatcherQueue;
        Title = "DeepSeekCHAN";
        ToolTipService.SetToolTip(this.MinimizeButton, Loc.Get("L.Common.Minimize"));
        ToolTipService.SetToolTip(this.MaximizeButton, Loc.Get("L.Common.Maximize"));
        ToolTipService.SetToolTip(this.CloseButton, Loc.Get("L.Common.Close"));

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            this.appWindow = AppWindow.GetFromWindowId(id);
            this.presenter = this.appWindow.Presenter as OverlappedPresenter;
            this.presenter?.SetBorderAndTitleBar(true, false);
            this.appWindow.Resize(new SizeInt32(1920, 1080));

            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) this.appWindow.SetIcon(icon);

            this.appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(this.TitleBarDragRegion);

            this.appWindow.Closing += AppWindow_Closing;
            this.appWindow.Changed += (_, args) =>
            {
                if (args.DidPresenterChange) this.UpdateMaximizeGlyph();
            };
            this.UpdateMaximizeGlyph();
            SystemBackdrop = new MicaBackdrop();
        }
        catch { }

        // 默认起始页由设置决定；找不到对应 Tag 时回落到第一个导航项。
        NavigationViewItem? startItem = null;
        foreach (var item in Nav.MenuItems)
        {
            if (item is NavigationViewItem { Tag: string tag } && string.Equals(tag, App.Settings.StartPage, StringComparison.OrdinalIgnoreCase))
            {
                startItem = (NavigationViewItem)item;
                break;
            }
        }
        Nav.SelectedItem = startItem ?? Nav.MenuItems[0];
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || !DefragService.IsRunning) return;
        args.Cancel = true;
        if (_closeDialogOpen) return;
        _closeDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = this.Content?.XamlRoot,
                Title = Loc.Get("L.Defrag.CloseTitle"),
                Content = Loc.Get("L.Defrag.CloseMessage"),
                PrimaryButtonText = Loc.Get("L.Defrag.CloseConfirm"),
                CloseButtonText = Loc.Get("L.Common.Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                _allowClose = true;
                DefragService.Stop();
                this.Close();
            }
        }
        catch { }
        finally { _closeDialogOpen = false; }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => this.presenter?.Minimize();

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (this.presenter is null) return;
        if (this.presenter.State == OverlappedPresenterState.Maximized)
        {
            this.presenter.Restore();
        }
        else
        {
            this.presenter.Maximize();
        }
        this.UpdateMaximizeGlyph();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => this.Close();

    private void TitleBar_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => this.Maximize_Click(sender, e);

    private void CloseButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        this.CloseButton.Background = new SolidColorBrush(Color.FromArgb(255, 232, 17, 35));
        this.CloseButton.Foreground = new SolidColorBrush(Colors.White);
    }

    private void CloseButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        this.CloseButton.Background = new SolidColorBrush(Colors.Transparent);
        this.CloseButton.Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
    }

    private void UpdateMaximizeGlyph()
    {
        if (this.MaximizeButton is null) return;
        this.MaximizeButton.Content = this.presenter?.State == OverlappedPresenterState.Maximized ? "\uE923" : "\uE922";
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string tag }) return;
        Type? page = tag switch
        {
            "home" => typeof(HomePage),
            "hardware" => typeof(HardwarePage),
            "defrag" => typeof(DefragPage),
            "cleanup" => typeof(CleanupPage),
            "registry" => typeof(RegistryPage),
            "drivers" => typeof(DriverPage),
            "apps" => typeof(AppsPage),
            "features" => typeof(FeaturesPage),
            "updates" => typeof(UpdatesPage),
            "powerplans" => typeof(PowerPlansPage),
            "deploy" => typeof(DeployPage),
            "iso" => typeof(IsoPage),
            "advancedrun" => typeof(AdvancedRunPage),
            "settings" => typeof(SettingsPage),
            _ => null,
        };
        if (page is not null) ContentFrame.Navigate(page);
    }
}