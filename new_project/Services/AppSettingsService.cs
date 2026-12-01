using new_project.ViewModels;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Storage;

namespace new_project.Services;

//外观主题选项；配置与书籍业务数据分开保存。
public enum AppThemeMode
{
    System,
    Light,
    Dark
}

//窗口背景材质选项。
public enum AppBackdropMode
{
    Mica,
    MicaAlt,
    Acrylic,
    AcrylicThin
}

//应用级配置对象，序列化至本地 JSON 文件。
public sealed class AppSettings
{
    //未设置时沿用系统外观和默认背景材质。
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public AppBackdropMode Backdrop { get; set; } = AppBackdropMode.Mica;
    public ReaderOpenMode ReaderOpenMode { get; set; } = ReaderOpenMode.ReaderWindow;
    public string TxtFontFamily { get; set; } = "Segoe UI";
    public double TxtFontSize { get; set; } = 20;
    public double TxtLineSpacing { get; set; } = 1.5;
}

public static class AppSettingsService
{
    //设置存放于应用本地配置目录，不写入书库数据库。
    private const string SettingsFileName = "settings.json";
    //使用 Web 默认命名规则并格式化输出，方便检查配置内容。
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    //当前进程共享的设置实例，页面更改后由 SaveAsync 写入。
    public static AppSettings Current { get; private set; } = new();

    private static string SettingsPath => Path.Combine(
        ApplicationData.Current.LocalFolder.Path,
        SettingsFileName);

    //缺少或损坏配置时使用默认对象；设置属于 JSON 配置而非书库业务数据。
    public static async Task LoadAsync()
    {
        try
        {
            //首次运行或文件缺失时保留代码定义的默认设置。
            if (!File.Exists(SettingsPath))
            {
                return;
            }

            await using var stream = File.OpenRead(SettingsPath);
            Current = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions)
                ?? new AppSettings();
        }
        catch
        {
            //配置损坏或不可读时恢复默认值，避免阻止应用启动。
            Current = new AppSettings();
        }
    }

    //每次设置变更后覆盖保存当前快照，确保下次启动恢复用户选择。
    public static async Task SaveAsync()
    {
        //确保配置目录存在，再覆盖写入当前设置快照。
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        await using var stream = File.Create(SettingsPath);
        await JsonSerializer.SerializeAsync(stream, Current, JsonOptions);
    }
}
