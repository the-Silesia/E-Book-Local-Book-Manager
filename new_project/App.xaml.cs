using Microsoft.UI.Xaml;
using new_project.Services;
using new_project.ViewModels;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace new_project
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        //保存当前主窗口引用，供跨页面窗口操作和系统窗口句柄访问使用。
        public static Window? CurrentWindow { get; private set; }
        //主题服务在应用级共享，避免页面各自维护互相冲突的主题状态。
        public static DevWinUI.ThemeService ThemeService { get; } =
            new DevWinUI.ThemeService().ConfigureAutoSave(false);
        //书库数据与书单状态贯穿应用生命周期，由所有页面共享。
        public static BooksViewModel LibraryViewModel { get; } = new();
        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            //加载应用级 XAML 资源和组件。
            InitializeComponent();
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            //先恢复用户设置，再创建窗口以确保初始主题和阅读器选项生效。
            await AppSettingsService.LoadAsync();
            CurrentWindow = new MainWindow();
            //激活主窗口并进入应用界面。
            CurrentWindow.Activate();
        }
    }
}
