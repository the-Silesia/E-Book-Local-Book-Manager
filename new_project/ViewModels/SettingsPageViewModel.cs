using new_project.Services;

namespace new_project.ViewModels;

//保留阅读器打开位置设置选项，UI 开关可在后续版本接入。
public enum ReaderOpenMode
{
    //在独立窗口中展示阅读器。
    ReaderWindow,
    //使用主窗口中的阅读器页面。
    MainWindow
}

public class SettingsPageViewModel
{
    //读取应用设置中的当前模式；赋值后由页面保存配置文件。
    public ReaderOpenMode ReaderOpenMode
    {
        get => AppSettingsService.Current.ReaderOpenMode;
        set => AppSettingsService.Current.ReaderOpenMode = value;
    }
}
