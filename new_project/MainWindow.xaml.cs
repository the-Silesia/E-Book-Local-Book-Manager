using DevWinUI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using new_project.Models;
using new_project.Services;
using new_project.ViewModels;
using new_project.Views;
using System.Collections.Generic;
using Windows.ApplicationModel.Resources;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace new_project
{
    /// <summary>
    /// An empty window that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class MainWindow : Window, IReaderHost
    {
        //主窗口与阅读器窗口共用标题长度上限，超长标题统一省略。
        private const int MaxReaderTitleLength = 40;
        private static readonly ResourceLoader ResourceLoader = ResourceLoader.GetForViewIndependentUse();
        //保留窗口化 presenter，以便退出全屏时恢复原窗口状态。
        private readonly OverlappedPresenter _windowedPresenter;
        //持有独立阅读窗口引用，主窗口关闭期间可正确释放事件订阅。
        private readonly List<ReaderWindow> _readerWindows = [];

        //设置页及阅读入口读取当前应用级阅读器打开模式。
        public SettingsPageViewModel Settings { get; } = new();

        //初始化主窗口主题、标题栏、最小尺寸及默认导航页面。
        public MainWindow()
        {
            InitializeComponent();
            //建立主题服务与当前窗口的关联。
            App.ThemeService.Initialize(this);
            WindowRootGrid.ActualThemeChanged += WindowRootGrid_ActualThemeChanged;
            Title = ResourceLoader.GetString("mainWindow_Title");
            mainWindowTitleBar.Subtitle = string.Empty;
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1525, 1000));
            UpdateWindowIcon();
            //应用持久化的主题、背景和自定义标题栏设置。
            SetTheme(AppSettingsService.Current.Theme);
            ApplyBackdrop(AppSettingsService.Current.Backdrop);
            //主窗口启用扩展标题栏后，将 WinUI TitleBar 注册为拖动区域。
            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(mainWindowTitleBar);
            if (this.ExtendsContentIntoTitleBar)
            {
                //标题栏按钮适应TitleBar高度
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            }
            //限制窗口最小可用尺寸，确保卡片和导航区域可见。
            _windowedPresenter = OverlappedPresenter.Create();
            _windowedPresenter.PreferredMinimumWidth = 925;
            _windowedPresenter.PreferredMinimumHeight = 600;
            AppWindow.SetPresenter(_windowedPresenter);
            //导航完成后同步窗口导航按钮状态。
            mainWindowNavFrame.Navigated += MainWindowNavFrame_Navigated;
            //初始化导航
            mainWindowNavFrame.Navigate(typeof(HomePage));
        }

        //立即应用主题并更新配置内存态，保存操作由设置页统一执行。
        public void SetTheme(AppThemeMode theme)
        {
            AppSettingsService.Current.Theme = theme;
            _ = App.ThemeService.SetElementThemeWithoutSaveAsync(ToElementTheme(theme));
            UpdateWindowIcon();
            foreach (var readerWindow in _readerWindows)
            {
                readerWindow.SetTheme(theme);
            }
        }

        private void WindowRootGrid_ActualThemeChanged(FrameworkElement sender, object args) =>
            UpdateWindowIcon();

        private void UpdateWindowIcon()
        {
            var theme = WindowRootGrid.ActualTheme;
            mainWindowIconSource.ImageSource = WindowIconService.GetIconImage(theme);
            AppWindow.SetIcon(WindowIconService.GetIconPath(theme));
        }

        //立即应用背景材质并更新配置内存态。
        public void ApplyBackdrop(AppBackdropMode backdrop)
        {
            AppSettingsService.Current.Backdrop = backdrop;
            _ = App.ThemeService.SetBackdropTypeWithoutSaveAsync(ToBackdropType(backdrop));
        }

        //映射应用配置枚举到 WinUI 页面主题。
        private static ElementTheme ToElementTheme(AppThemeMode theme) => theme switch
        {
            AppThemeMode.Light => ElementTheme.Light,
            AppThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        //映射应用配置枚举到 DevWinUI 背景材质。
        private static BackdropType ToBackdropType(AppBackdropMode backdrop) => backdrop switch
        {
            AppBackdropMode.MicaAlt => BackdropType.MicaAlt,
            AppBackdropMode.Acrylic => BackdropType.Acrylic,
            AppBackdropMode.AcrylicThin => BackdropType.AcrylicThin,
            _ => BackdropType.Mica
        };

        //更新主窗口标题栏的副标题区域。
        public void SetTitleBarSubtitle(string? subtitle)
        {
            mainWindowTitleBar.Subtitle = subtitle ?? string.Empty;
        }

        //依据设置在独立窗口或主窗口 Frame 中打开书籍。
        public void OpenBook(Book book)
        {
            if (Settings.ReaderOpenMode == ReaderOpenMode.ReaderWindow)
            {
                //主窗口持有阅读窗口，直到收到 Closed 事件后移除引用。
                var readerWindow = new ReaderWindow(book);
                _readerWindows.Add(readerWindow);
                readerWindow.Closed += ReaderWindow_Closed;
                readerWindow.Activate();
                return;
            }

            //嵌入模式通过导航参数把标题与全屏能力回传给主窗口。
            mainWindowNavFrame.Navigate(
                typeof(ReaderPage),
                new ReaderPageNavigationParameter(book.Id, this));
        }

        //阅读器宿主接口：标题最多显示 40 个字符。
        public void SetReaderTitle(string? title)
        {
            SetTitleBarSubtitle(TruncateReaderTitle(title));
        }

        //ReaderPage 通过宿主统一切换窗口全屏状态。
        public bool ToggleReaderFullscreen()
        {
            return ToggleFullScreen();
        }

        //ReaderPage 离开全屏时恢复主窗口外壳。
        public void ExitReaderFullscreen()
        {
            ExitFullScreen();
        }

        //保留标题末尾字符时用省略号提示文本已截断。
        private static string? TruncateReaderTitle(string? title)
        {
            if (string.IsNullOrEmpty(title) || title.Length <= MaxReaderTitleLength)
            {
                return title;
            }

            return string.Concat(title[..(MaxReaderTitleLength - 1)], "…");
        }

        //独立阅读窗口关闭后取消事件订阅并清理窗口引用。
        private void ReaderWindow_Closed(object sender, WindowEventArgs args)
        {
            if (sender is ReaderWindow readerWindow)
            {
                readerWindow.Closed -= ReaderWindow_Closed;
                _readerWindows.Remove(readerWindow);
            }
        }

        //全屏状态由当前 AppWindow presenter 类型确定。
        public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

        //切换全屏并同步隐藏/显示主窗口导航外壳。
        public bool ToggleFullScreen()
        {
            if (IsFullScreen)
            {
                ExitFullScreen();
            }
            else
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                SetReaderShellVisibility(false);
            }

            return IsFullScreen;
        }

        //退出全屏后恢复此前创建的窗口化 presenter。
        public void ExitFullScreen()
        {
            if (IsFullScreen)
            {
                AppWindow.SetPresenter(_windowedPresenter);
            }

            SetReaderShellVisibility(true);
        }

        //隐藏标题栏和导航面板，保留页面内容作为全屏阅读区域。
        private void SetReaderShellVisibility(bool isVisible)
        {
            mainWindowTitleBar.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            mainWindowNavView.IsPaneVisible = isVisible;
        }

        //标题栏返回按钮沿主 Frame 导航历史返回。
        private void MainWindowTitleBar_BackRequested(TitleBar sender, object args)
        {
            if (mainWindowNavFrame.CanGoBack)
            {
                mainWindowNavFrame.GoBack();
            }
        }

        //标题栏窗格按钮控制 NavigationView 菜单展开状态。
        private void MainWindowTitleBar_PaneToggleRequested(TitleBar sender, object args)
        {
            mainWindowNavView.IsPaneOpen = !mainWindowNavView.IsPaneOpen;
        }

        //搜索框只向实现搜索契约的当前页面转发查询。
        private void MainWindowSearchingBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (mainWindowNavFrame.Content is IBookSearchPage searchablePage)
            {
                searchablePage.SetBookSearchQuery(sender.Text);
            }
        }

        //根据导航菜单项或设置入口选择目标页面。
        private void mainWindowNavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            if (args.IsSettingsInvoked)
            {
                if (mainWindowNavFrame.CurrentSourcePageType != typeof(SettingsPage))
                {
                    mainWindowNavFrame.Navigate(typeof(SettingsPage), null, args.RecommendedNavigationTransitionInfo);
                }
                return;
            }
            if (args.InvokedItemContainer is NavigationViewItem item)
            {
                var pageType = item.Tag?.ToString() switch
                {
                    "Home" => typeof(HomePage),
                    "Collection" => typeof(FavoritePage),
                    "List" => typeof(ListPage),
                    _ => null
                };
                if (pageType != null && mainWindowNavFrame.CurrentSourcePageType != pageType)
                {
                    mainWindowNavFrame.Navigate(pageType, null, args.RecommendedNavigationTransitionInfo);
                }
            }
        }
        //导航完成后根据页面类型更新后退按钮和搜索内容状态。
        private void MainWindowNavFrame_Navigated(object sender, NavigationEventArgs e)
        {
            //更新标题栏回退按钮可见性
            mainWindowTitleBar.IsBackButtonVisible = mainWindowNavFrame.CanGoBack;
            NavigationViewItem? targetItem = null;
            if (e.SourcePageType == typeof(HomePage))
                targetItem = FindMenuItemByTag("Home");
            else if (e.SourcePageType == typeof(FavoritePage))
                targetItem = FindMenuItemByTag("Collection");
            else if (e.SourcePageType == typeof(ListPage))
                targetItem = FindMenuItemByTag("List");
            else if (e.SourcePageType == typeof(SettingsPage))
            {
                mainWindowNavView.SelectedItem = mainWindowNavView.SettingsItem;
                return;
            }
            if (targetItem != null)
            {
                mainWindowNavView.SelectedItem = targetItem;
            }

            if (mainWindowNavFrame.Content is IBookSearchPage searchablePage
                && mainWindowTitleBar.Content is AutoSuggestBox searchBox)
            {
                searchablePage.SetBookSearchQuery(searchBox.Text);
            }
        }
        private NavigationViewItem? FindMenuItemByTag(string tag)
        {
            foreach (var item in mainWindowNavView.MenuItems)
            {
                if (item is NavigationViewItem navItem && navItem.Tag?.ToString() == tag)
                    return navItem;
            }
            return null;
        }
    }
}
