namespace new_project.Views;

//阅读器页面与承载窗口之间的最小交互契约。
public interface IReaderHost
{
    //根据阅读状态更新宿主标题。
    void SetReaderTitle(string? title);

    //切换宿主全屏状态并返回切换后的状态。
    bool ToggleReaderFullscreen();

    //退出宿主全屏状态。
    void ExitReaderFullscreen();
}

//页面导航参数同时携带书籍数据库 ID 与窗口宿主能力。
public sealed record ReaderPageNavigationParameter(int BookId, IReaderHost Host);
