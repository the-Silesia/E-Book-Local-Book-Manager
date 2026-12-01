using DevWinUI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using new_project.Models;
using new_project.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace new_project.Views;

/// <summary>
/// An empty window that can be used on its own or navigated to within a Frame.
/// </summary>
public sealed partial class ReaderWindow : Window, IReaderHost
{
    //独立阅读窗口标题长度与主窗口标题规则保持一致。
    private const int MaxTitleLength = 40;
    //用于退出全屏时恢复窗口化 presenter。
    private readonly OverlappedPresenter _windowedPresenter;

    //创建单书阅读窗口并将当前窗口作为阅读器宿主。
    //初始化窗口外观、标题并导航至选定书籍。
    public ReaderWindow(Book book)
    {
        InitializeComponent();
        App.ThemeService.Initialize(this);
        WindowRootGrid.ActualThemeChanged += WindowRootGrid_ActualThemeChanged;
        //启用扩展标题栏，让自定义标题栏承担窗口拖动区域。
        this.ExtendsContentIntoTitleBar = true;
        this.SetTitleBar(ReaderWindow_TitleBar);
        SetTheme(AppSettingsService.Current.Theme);
        ApplyBackdrop(AppSettingsService.Current.Backdrop);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1525, 1000));
        UpdateWindowIcon();
        //为窗口设置合理最小尺寸并创建返回用的窗口化 presenter。
        _windowedPresenter = OverlappedPresenter.Create();
        _windowedPresenter.PreferredMinimumWidth = 925;
        _windowedPresenter.PreferredMinimumHeight = 600;
        AppWindow.SetPresenter(_windowedPresenter);
        SetReaderTitle(book.Title);
        ReaderFrame.Navigate(
            typeof(ReaderPage),
            new ReaderPageNavigationParameter(book.Id, this));
        //窗口关闭前保存阅读位置，避免短时间关闭丢失进度。
        Closed += ReaderWindow_Closed;
    }

    //将应用主题应用到当前阅读窗口。
    public void SetTheme(AppThemeMode theme)
    {
        //主题服务负责通知当前窗口的 WinUI 元素更新视觉主题。
        _ = App.ThemeService.SetElementThemeWithoutSaveAsync(theme switch
        {
            AppThemeMode.Light => ElementTheme.Light,
            AppThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        });
        UpdateWindowIcon();
    }

    private void WindowRootGrid_ActualThemeChanged(FrameworkElement sender, object args) =>
        UpdateWindowIcon();

    private void UpdateWindowIcon()
    {
        var theme = WindowRootGrid.ActualTheme;
        readerWindowIconSource.ImageSource = WindowIconService.GetIconImage(theme);
        AppWindow.SetIcon(WindowIconService.GetIconPath(theme));
    }

    private void WindowRootGrid_Unloaded(object sender, RoutedEventArgs e) =>
        WindowRootGrid.ActualThemeChanged -= WindowRootGrid_ActualThemeChanged;

    //将应用背景材质应用到当前阅读窗口。
    public void ApplyBackdrop(AppBackdropMode backdrop)
    {
        //这里仅应用材质；持久化仍由设置页写入 JSON。
        _ = App.ThemeService.SetBackdropTypeWithoutSaveAsync(backdrop switch
        {
            AppBackdropMode.MicaAlt => BackdropType.MicaAlt,
            AppBackdropMode.Acrylic => BackdropType.Acrylic,
            AppBackdropMode.AcrylicThin => BackdropType.AcrylicThin,
            _ => BackdropType.Mica
        });
    }

    //页面完成导航前保存进度，随后窗口关闭。
    private async void ReaderWindow_Closed(object sender, WindowEventArgs args)
    {
        if (ReaderFrame.Content is ReaderPage readerPage)
        {
            await readerPage.SaveProgressOnCloseAsync();
        }
    }

    //标题超过上限时末尾替换为省略号。
    private static string TruncateTitle(string title)
    {
        return title.Length <= MaxTitleLength
            ? title
            : string.Concat(title[..(MaxTitleLength - 1)], "…");
    }

    //同步设置系统窗口标题和自定义标题栏标题。
    public void SetReaderTitle(string? title)
    {
        var truncatedTitle = TruncateTitle(title ?? string.Empty);
        Title = truncatedTitle;
        ReaderWindow_TitleBar.Title = truncatedTitle;
    }

    //切换独立窗口全屏状态。
    public bool ToggleReaderFullscreen()
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            ExitReaderFullscreen();
        }
        else
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }

        return AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    }

    //退出全屏并恢复窗口化 presenter。
    public void ExitReaderFullscreen()
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            AppWindow.SetPresenter(_windowedPresenter);
        }
    }
}
