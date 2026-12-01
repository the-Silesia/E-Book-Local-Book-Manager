using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using new_project.Services;
using new_project.ViewModels;
using System;
using System.IO;
using Windows.ApplicationModel.Resources;
using Windows.System;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace new_project.Views;

/// <summary>
/// An empty page that can be used on its own or navigated to within a Frame.
/// </summary>
public sealed partial class SettingsPage : Page
{
    //设置页面通过主窗口接口即时应用主题和背景。
    private static readonly ResourceLoader ResourceLoader = ResourceLoader.GetForViewIndependentUse();
    private MainWindow? MainWindow => App.CurrentWindow as MainWindow;
    //封面缓存操作集中调用共享的缓存服务实现。
    private readonly BookCoverService _bookCoverService = new();

    //根据 JSON 设置初始化选项和阅读器打开模式。
    public SettingsPage()
    {
        InitializeComponent();
        AddThemeOptions();
        AddBackdropOptions();
        ReaderOpenModeToggleSwitch.IsOn =
            AppSettingsService.Current.ReaderOpenMode == ReaderOpenMode.ReaderWindow;
    }

    //主题变更立即应用，并保存到应用设置 JSON。
    private async void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeComboBox.SelectedItem is ComboBoxItem { Tag: AppThemeMode theme })
        {
            MainWindow?.SetTheme(theme);
            await AppSettingsService.SaveAsync();
        }
    }

    //背景材质变更后立即应用并持久化。
    private async void BackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BackdropComboBox.SelectedItem is ComboBoxItem { Tag: AppBackdropMode backdrop })
        {
            MainWindow?.ApplyBackdrop(backdrop);
            await AppSettingsService.SaveAsync();
        }
    }

    //切换独立窗口/主窗口阅读模式并保存配置。
    private async void ReaderOpenModeToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch toggleSwitch)
        {
            AppSettingsService.Current.ReaderOpenMode = toggleSwitch.IsOn
                ? ReaderOpenMode.ReaderWindow
                : ReaderOpenMode.MainWindow;
            await AppSettingsService.SaveAsync();
        }
    }

    //以当前配置值构建主题下拉选项。
    private void AddThemeOptions()
    {
        AddOption(ThemeComboBox, GetString("SettingsPage_ThemeOption_System"), AppThemeMode.System, AppSettingsService.Current.Theme);
        AddOption(ThemeComboBox, GetString("SettingsPage_ThemeOption_Light"), AppThemeMode.Light, AppSettingsService.Current.Theme);
        AddOption(ThemeComboBox, GetString("SettingsPage_ThemeOption_Dark"), AppThemeMode.Dark, AppSettingsService.Current.Theme);
    }

    //以当前配置值构建背景材质下拉选项。
    private void AddBackdropOptions()
    {
        AddOption(BackdropComboBox, GetString("SettingsPage_BackdropOption_Mica"), AppBackdropMode.Mica, AppSettingsService.Current.Backdrop);
        AddOption(BackdropComboBox, GetString("SettingsPage_BackdropOption_MicaAlt"), AppBackdropMode.MicaAlt, AppSettingsService.Current.Backdrop);
        AddOption(BackdropComboBox, GetString("SettingsPage_BackdropOption_Acrylic"), AppBackdropMode.Acrylic, AppSettingsService.Current.Backdrop);
        AddOption(BackdropComboBox, GetString("SettingsPage_BackdropOption_AcrylicThin"), AppBackdropMode.AcrylicThin, AppSettingsService.Current.Backdrop);
    }

    //创建单个 ComboBox 选项并选中与当前配置匹配的项。
    private static void AddOption<T>(ComboBox comboBox, string content, T tag, T selectedTag)
    {
        var item = new ComboBoxItem
        {
            Content = content,
            Tag = tag
        };
        comboBox.Items.Add(item);
        if (Equals(tag, selectedTag))
        {
            comboBox.SelectedItem = item;
        }
    }

    //在系统文件管理器中打开封面缓存目录。
    private async void OpenCacheFolderButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(BookCoverService.CacheFolderPath);
        await Launcher.LaunchFolderPathAsync(BookCoverService.CacheFolderPath);
    }

    //清理前二次确认，避免误删所有生成封面缓存。
    private async void ClearCoverCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = GetString("SettingsPage_ClearCoverCacheDialog_Title"),
            Content = GetString("SettingsPage_ClearCoverCacheDialog_Content"),
            PrimaryButtonText = GetString("SettingsPage_ClearCoverCacheDialog_PrimaryButtonText"),
            CloseButtonText = GetString("SettingsPage_ClearCoverCacheDialog_CloseButtonText"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await _bookCoverService.ClearCoverCacheAsync();
        }
        catch (Exception exception)
        {
            var errorDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = GetString("SettingsPage_ClearCoverCacheErrorDialog_Title"),
                Content = exception.Message,
                CloseButtonText = GetString("SettingsPage_ClearCoverCacheErrorDialog_CloseButtonText")
            };
            await errorDialog.ShowAsync();
        }
    }

    //读取本地化设置文案。
    private static string GetString(string resourceKey)
    {
        return ResourceLoader.GetString(resourceKey);
    }
}
