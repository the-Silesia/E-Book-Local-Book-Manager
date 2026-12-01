using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using new_project.Models;
using new_project.Models.Repository;
using new_project.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace new_project.Views;

public sealed partial class ReaderPage : Page
{
    //阅读器负责格式加载、阅读位置恢复、分页输入和进度持久化。
    private const int MaxTitleBarSubtitleLength = 40;
    //当前书籍使用数据库主键加载，避免页面间复制完整模型。
    private Book? _book;
    //文本滚动采用短延时合并连续 ViewChanged 事件再写库。
    private DispatcherQueueTimer? _saveTimer;
    //恢复滚动位置时忽略 ViewChanged，避免把恢复动作误当成用户阅读。
    private bool _isRestoringProgress;
    //进度统一表示为 0 到 1，分页和滚动模式共用。
    private double _progress;
    //分页模式下当前显示的零基页索引。
    private int _currentPageIndex;
    //目录图片书按文件名排序后的可读文件集合。
    private IReadOnlyList<StorageFile> _imageFiles = [];
    //归档图片书保留 ZIP 内相对条目路径，不解压用户源文件。
    private IReadOnlyList<string> _archiveImageEntryPaths = [];
    private bool _isArchiveImageCollection;
    //PDF 文档与流保持到页面离开时释放。
    private PdfDocument? _pdfDocument;
    private IRandomAccessStream? _pdfStream;
    private readonly FolderAccessService _folderAccessService = new();
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();
    //宿主负责窗口标题和全屏状态，阅读页不依赖具体窗口类型。
    private IReaderHost? _readerHost;

    //创建进度保存定时器并订阅其节流回调。
    public ReaderPage()
    {
        InitializeComponent();
        _saveTimer = DispatcherQueue.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(500);
        _saveTimer.Tick += SaveTimer_Tick;
    }

    //导航进入时校验参数、加载书籍、恢复位置并记录打开时间。
    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        //无效导航参数无法定位书籍，直接提示并终止加载。
        if (e.Parameter is not ReaderPageNavigationParameter navigationParameter)
        {
            await ShowErrorAsync(GetString("ReaderPage_Error_InvalidBookParameter"));
            return;
        }

        _readerHost = navigationParameter.Host;
        var bookId = navigationParameter.BookId;

        //从数据库读取最新状态，避免使用可能过期的页面对象。
        try
        {
            _book = await DataAccess.GetBookAsync(bookId);
            //书籍已删除时提示用户并返回前一页。
            if (_book is null)
            {
                await ShowErrorAsync(GetString("ReaderPage_Error_BookNotFound"));
                Frame?.GoBack();
                return;
            }

            //恢复持久化位置后加载格式内容，再记录本次打开时间。
            _readerHost.SetReaderTitle(_book.Title);
            _readerHost.ExitReaderFullscreen();
            _progress = ParseProgress(_book.ReadingProgress);
            await LoadBookContentAsync(_book);

            //只有正常完成内容加载后才将本次打开时间写入阅读进度。
            var lastOpened = DateTimeOffset.UtcNow;
            await DataAccess.UpdateReadingProgressAsync(_book.Id, FormatProgress(_progress), lastOpened);
            _book.DateLastOpened = lastOpened;

            //分页进度换算为页索引；文本进度在布局后恢复滚动位置。
            if (IsPagedReader)
            {
                _currentPageIndex = GetPageIndexFromProgress(_progress, GetPagedPageCount());
                await ShowPagedPageAsync();
            }
            else
            {
                DispatcherQueue.TryEnqueue(ApplySavedProgress);
            }
        }
            //打开失败时保留底层异常信息供用户排查。
        catch (Exception exception)
        {
            await ShowErrorAsync(string.Format(
                GetString("ReaderPage_Error_OpenBook"),
                exception.Message));
        }
    }

    //离开页面时保存最终进度并释放 PDF 等分页资源。
    protected override async void OnNavigatedFrom(NavigationEventArgs e)
    {
        await SaveProgressAsync();
        _readerHost?.SetReaderTitle(null);
        _readerHost?.ExitReaderFullscreen();
        DisposePagedResources();
        base.OnNavigatedFrom(e);
    }

    //PDF、压缩图片或目录图片都采用分页呈现。
    private bool IsPagedReader =>
        _pdfDocument is not null || _isArchiveImageCollection || _imageFiles.Count > 0;

    //按支持格式选择文本滚动、图片分页或 PDF 分页视图。
    private async Task LoadBookContentAsync(Book book)
    {
        ResetPagedReader();

        if (book.Format == BookFormat.ImageCollection)
        {
            await LoadImageCollectionAsync(book);
            return;
        }

        if (book.Format == BookFormat.Pdf)
        {
            await LoadPdfAsync(book);
            return;
        }

        if (book.Format != BookFormat.Text)
        {
            throw new NotSupportedException(GetString("ReaderPage_Error_UnsupportedFormat"));
        }

        //文本模式显示滚动容器并隐藏分页控件。
        ReaderScrollViewer.Visibility = Visibility.Visible;
        PageNumberBox.Visibility = Visibility.Collapsed;
        PageCountText.Visibility = Visibility.Collapsed;
        ReadingProgressText.Visibility = Visibility.Visible;
        ReaderTextBlock.Text = await ReadTextAsync(book);
        UpdateProgressDisplay();
    }

    //加载目录图片或归档图片，并根据来源构建页列表。
    private async Task LoadImageCollectionAsync(Book book)
    {
        ReaderScrollViewer.Visibility = Visibility.Collapsed;
        PagedReaderPanel.Visibility = Visibility.Visible;
        PreviousPageButton.Visibility = Visibility.Visible;
        NextPageButton.Visibility = Visibility.Visible;
        PageNumberBox.Visibility = Visibility.Visible;
        PageCountText.Visibility = Visibility.Visible;
        ReadingProgressText.Visibility = Visibility.Collapsed;

        //归档图片书从 JSON 中恢复 ZIP 条目清单，避免解压到源目录。
        if (!string.IsNullOrWhiteSpace(book.ArchiveImageEntryPathsJson))
        {
            _isArchiveImageCollection = true;
            _archiveImageEntryPaths = JsonSerializer.Deserialize<List<string>>(
                book.ArchiveImageEntryPathsJson) ?? [];
            if (_archiveImageEntryPaths.Count == 0)
            {
                throw new InvalidDataException(GetString("ReaderPage_Error_NoImages"));
            }

            return;
        }

        //目录图片书通过保存的授权令牌恢复源文件夹。
        var folder = await TryGetFolderAsync(book.SourceAccessToken, book.RelativePath);
        if (folder is null)
        {
            throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
        }

        //仅收集支持格式并使用稳定文件名顺序确定翻页顺序。
        _imageFiles = (await folder.GetFilesAsync())
            .Where(file => IsImageFile(file.FileType))
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (_imageFiles.Count == 0)
        {
            throw new InvalidDataException(GetString("ReaderPage_Error_NoImages"));
        }
    }

    //在用户授权目录内打开 PDF，并校验文档至少包含一页。
    private async Task LoadPdfAsync(Book book)
    {
        var file = await _folderAccessService.TryGetFileAsync(book.SourceAccessToken, book.RelativePath);
        if (file is null)
        {
            throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
        }

        _pdfStream = await file.OpenAsync(FileAccessMode.Read);
        _pdfDocument = await PdfDocument.LoadFromStreamAsync(_pdfStream);
        if (_pdfDocument.PageCount == 0)
        {
            throw new InvalidDataException(GetString("ReaderPage_Error_NoPages"));
        }

        //加载成功后切换到分页控件。
        ReaderScrollViewer.Visibility = Visibility.Collapsed;
        PagedReaderPanel.Visibility = Visibility.Visible;
        PreviousPageButton.Visibility = Visibility.Visible;
        NextPageButton.Visibility = Visibility.Visible;
        PageNumberBox.Visibility = Visibility.Visible;
        PageCountText.Visibility = Visibility.Visible;
        ReadingProgressText.Visibility = Visibility.Collapsed;
    }

    //渲染当前页并更新页码与进度显示。
    private async Task ShowPagedPageAsync()
    {
        //翻页完成后更新进度并重启节流保存计时器。
        var imageData = await ReadPagedImageAsync();
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(imageData);
        await writer.StoreAsync();
        await writer.FlushAsync();
        stream.Seek(0);

        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        PagedReaderImage.Source = bitmap;

        var pageCount = GetPagedPageCount();
        _progress = GetProgressFromPageIndex(_currentPageIndex, pageCount);
        UpdateProgressDisplay();
        UpdatePageNumberDisplay(pageCount);
        PreviousPageButton.IsEnabled = _currentPageIndex > 0;
        NextPageButton.IsEnabled = _currentPageIndex < pageCount - 1;
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    private async Task<byte[]> ReadPagedImageAsync()
    {
        //按照当前内容来源读取单页字节，不把临时渲染结果写入用户目录。
        //PDF 页面直接渲染到内存流，不产生额外源文件。
        if (_pdfDocument is not null)
        {
            using var stream = new InMemoryRandomAccessStream();
            using var page = _pdfDocument.GetPage((uint)_currentPageIndex);
            await page.RenderToStreamAsync(stream);
            stream.Seek(0);
            return await ReadRandomAccessStreamAsync(stream);
        }

        //压缩图片从 ZIP 条目读取到内存后显示，不解压修改原包。
        if (_isArchiveImageCollection)
        {
            var file = await _folderAccessService.TryGetFileAsync(
                _book?.SourceAccessToken,
                _book?.RelativePath ?? string.Empty);
            if (file is null)
            {
                throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
            }

            await using var inputStream = await file.OpenStreamForReadAsync();
            using var archive = new ZipArchive(inputStream, ZipArchiveMode.Read);
            var expectedPath = NormalizeArchivePath(_archiveImageEntryPaths[_currentPageIndex]);
            var entry = archive.Entries.FirstOrDefault(candidate =>
                string.Equals(
                    NormalizeArchivePath(candidate.FullName),
                    expectedPath,
                    StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                throw new FileNotFoundException(GetString("ReaderPage_Error_ImageNotFound"));
            }

            await using var entryStream = entry.Open();
            using var memoryStream = new MemoryStream();
            await entryStream.CopyToAsync(memoryStream);
            return memoryStream.ToArray();
        }

        //普通图片文件只读打开并复制到临时内存流。
        await using var imageStream = await _imageFiles[_currentPageIndex].OpenStreamForReadAsync();
        using var imageMemoryStream = new MemoryStream();
        await imageStream.CopyToAsync(imageMemoryStream);
        return imageMemoryStream.ToArray();
    }

    //把 WinRT 随机访问流内容复制为图片控件可用的字节数组。
    private static async Task<byte[]> ReadRandomAccessStreamAsync(IRandomAccessStream stream)
    {
        var size = checked((uint)stream.Size);
        var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        reader.Dispose();
        return bytes;
    }

    //点击上一页按钮沿统一分页导航路径处理边界与进度保存。
    private async void PreviousPageButton_Click(object sender, RoutedEventArgs e)
    {
        await NavigatePagedPageAsync(-1);
    }

    //回车提交输入页码，避免文本框焦点状态下触发其他快捷键。
    private async void PageNumberBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            await CommitPageNumberAsync();
            e.Handled = true;
        }
    }

    //失去焦点时也提交页码，覆盖鼠标操作场景。
    private async void PageNumberBox_LostFocus(object sender, RoutedEventArgs e)
    {
        await CommitPageNumberAsync();
    }

    //只接受有效整数页码；非法输入恢复为当前页并不改变进度。
    private async Task CommitPageNumberAsync()
    {
        //文本模式没有页码输入，忽略提交请求。
        if (!IsPagedReader)
        {
            return;
        }

        var pageCount = GetPagedPageCount();
        var pageNumber = PageNumberBox.Value;
        //拒绝 NaN、小数以及超出当前文档页数的输入。
        if (double.IsNaN(pageNumber)
            || pageNumber < 1
            || pageNumber > pageCount
            || pageNumber != Math.Truncate(pageNumber))
        {
            UpdatePageNumberDisplay(pageCount);
            return;
        }

        var pageIndex = (int)pageNumber - 1;
        //相同页码只刷新输入控件，不重复渲染或写入进度。
        if (pageIndex == _currentPageIndex)
        {
            UpdatePageNumberDisplay(pageCount);
            return;
        }

        _currentPageIndex = pageIndex;
        await ShowPagedPageAsync();
        await SaveProgressAsync();
    }

    //统一设置页码输入范围、当前页和总页数提示。
    private void UpdatePageNumberDisplay(int pageCount)
    {
        PageNumberBox.Minimum = 1;
        PageNumberBox.Maximum = pageCount;
        PageNumberBox.Value = _currentPageIndex + 1;
        PageCountText.Text = string.Format(
            GetString("ReaderPage_PageCount"),
            pageCount);
    }

    //点击下一页按钮走统一分页导航。
    private async void NextPageButton_Click(object sender, RoutedEventArgs e)
    {
        await NavigatePagedPageAsync(1);
    }

    //鼠标滚轮只在分页模式处理，并按滚轮方向翻页。
    private async void ReaderContent_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        //文本滚动模式保留系统默认滚轮行为。
        if (!IsPagedReader)
        {
            return;
        }

        var wheelDelta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        //零位移不拦截事件，避免吞掉无效输入。
        if (wheelDelta == 0)
        {
            return;
        }

        e.Handled = true;
        await NavigatePagedPageAsync(wheelDelta < 0 ? 1 : -1);
    }

    //鼠标左右键点击分页画布可快速翻页，触屏不受此逻辑影响。
    private async void PagedReaderPanel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsPagedReader)
        {
            return;
        }

        //非鼠标设备不使用鼠标按键翻页规则。
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            return;
        }

        var properties = e.GetCurrentPoint(PagedReaderPanel).Properties;
        var direction = properties.IsLeftButtonPressed
            ? 1
            : properties.IsRightButtonPressed
                ? -1
                : 0;
        if (direction == 0)
        {
            return;
        }

        e.Handled = true;
        await NavigatePagedPageAsync(direction);
    }

        //全屏切换委托给窗口宿主，并同步底栏和图标显示。
    private void FullScreenToggleButton_Click(object sender, RoutedEventArgs e)
    {
        //没有有效宿主时无法切换窗口展示状态。
        if (_readerHost is null)
        {
            return;
        }

        var isFullScreen = _readerHost.ToggleReaderFullscreen();
        ReaderProgressPanel.Visibility = isFullScreen
            ? Visibility.Collapsed
            : Visibility.Visible;
        FullScreenToggleIcon.Glyph = isFullScreen ? "\uE73F" : "\uE740";
    }

    //左右方向键和空格支持分页，输入页码时不拦截键盘事件。
    private async void ReaderPageKeyboardAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        //文本模式或页码输入焦点状态下保留键盘默认行为。
        if (!IsPagedReader || PageNumberBox.FocusState != FocusState.Unfocused)
        {
            return;
        }

        //只响应明确支持的分页按键。
        var direction = sender.Key switch
        {
            Windows.System.VirtualKey.Left => -1,
            Windows.System.VirtualKey.Right => 1,
            Windows.System.VirtualKey.Space => 1,
            _ => 0
        };
        if (direction == 0)
        {
            return;
        }

        args.Handled = true;
        await NavigatePagedPageAsync(direction);
    }

    //对翻页方向取符号，统一处理按钮、键盘和鼠标输入。
    private async Task NavigatePagedPageAsync(int direction)
    {
        if (!IsPagedReader)
        {
            return;
        }

        var targetPageIndex = _currentPageIndex + Math.Sign(direction);
        //超出文档页边界时不改变当前页和进度。
        if (targetPageIndex < 0 || targetPageIndex >= GetPagedPageCount())
        {
            return;
        }

        _currentPageIndex = targetPageIndex;
        await ShowPagedPageAsync();
        await SaveProgressAsync();
    }

    //从授权根目录逐段恢复图片书所在文件夹。
    private async Task<StorageFolder?> TryGetFolderAsync(string? folderToken, string relativePath)
    {
        var folder = await _folderAccessService.TryGetFolderAsync(folderToken);
        //不可恢复的目录授权直接返回空结果。
        if (folder is null)
        {
            return null;
        }

        foreach (var segment in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            folder = await folder.GetFolderAsync(segment);
        }

        return folder;
    }

        //丢弃上一书籍的 PDF 流和图片列表，避免跨书籍残留状态。
    private void ResetPagedReader()
    {
        DisposePagedResources();
        _currentPageIndex = 0;
        _imageFiles = [];
        _archiveImageEntryPaths = [];
        _isArchiveImageCollection = false;
        ReaderScrollViewer.Visibility = Visibility.Collapsed;
        PagedReaderPanel.Visibility = Visibility.Collapsed;
        PreviousPageButton.Visibility = Visibility.Collapsed;
        NextPageButton.Visibility = Visibility.Collapsed;
    }

    //释放底层 PDF 流，避免离开页面后继续占用源文件。
    private void DisposePagedResources()
    {
        _pdfDocument = null;
        _pdfStream?.Dispose();
        _pdfStream = null;
    }

    //按当前文档类型返回 PDF 页数或图片清单长度。
    private int GetPagedPageCount()
    {
        return _pdfDocument is not null
            ? (int)_pdfDocument.PageCount
            : _isArchiveImageCollection
                ? _archiveImageEntryPaths.Count
                : _imageFiles.Count;
    }

    //把标准化进度映射到零基页索引并限制在有效范围内。
    private static int GetPageIndexFromProgress(double progress, int pageCount)
    {
        return pageCount <= 1
            ? 0
            : Math.Clamp((int)Math.Round(progress * (pageCount - 1)), 0, pageCount - 1);
    }

    //把当前分页索引反算为 0 到 1 的进度。
    private static double GetProgressFromPageIndex(int pageIndex, int pageCount)
    {
        return pageCount <= 1 ? 0 : (double)pageIndex / (pageCount - 1);
    }

    //阅读器只加载当前支持的图片扩展名。
    private static bool IsImageFile(string fileType)
    {
        return fileType is ".png" or ".jpg" or ".jpeg" or ".webp";
    }

    //归一化 ZIP 路径分隔符以匹配归档条目名称。
    private static string NormalizeArchivePath(string path)
    {
        return string.Join('/', path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
    }

    //文本滚动时更新进度并重启定时器合并短时间内的连续事件。
    private void ReaderScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        //恢复进度、书籍未加载或分页模式下不计算滚动进度。
        if (_isRestoringProgress || _book is null || IsPagedReader)
        {
            return;
        }

        _progress = ReaderScrollViewer.ScrollableHeight <= 0
            ? 0
            : Math.Clamp(ReaderScrollViewer.VerticalOffset / ReaderScrollViewer.ScrollableHeight, 0, 1);
        UpdateProgressDisplay();
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    //节流定时器触发后停止自身并保存当前进度。
    private async void SaveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        _saveTimer?.Stop();
        await SaveProgressAsync();
    }

    //在文本布局完成后恢复滚动位置，且期间忽略滚动事件。
    private void ApplySavedProgress()
    {
        _isRestoringProgress = true;
        if (ReaderScrollViewer.ScrollableHeight > 0)
        {
            ReaderScrollViewer.ChangeView(null, ReaderScrollViewer.ScrollableHeight * _progress, null, true);
        }

        UpdateProgressDisplay();
        _isRestoringProgress = false;
    }

    //持久化当前进度与 UTC 最后阅读时间，并同步应用级书籍模型。
    private async Task SaveProgressAsync()
    {
        //页面尚未完成书籍加载时没有可保存的进度记录。
        if (_book is null)
        {
            return;
        }

        _saveTimer?.Stop();
        _book.ReadingProgress = FormatProgress(_progress);
        _book.DateLastOpened = DateTimeOffset.UtcNow;
        await DataAccess.UpdateReadingProgressAsync(
            _book.Id,
            _book.ReadingProgress,
            _book.DateLastOpened.Value);

        //数据库写入成功后更新共享模型，驱动首页排序和进度显示。
        var sharedBook = App.LibraryViewModel.Books.FirstOrDefault(book => book.Id == _book.Id);
        if (sharedBook is not null && !ReferenceEquals(sharedBook, _book))
        {
            sharedBook.ReadingProgress = _book.ReadingProgress;
            sharedBook.DateLastOpened = _book.DateLastOpened;
        }
    }

    //独立阅读窗口关闭时调用同一保存实现。
    public Task SaveProgressOnCloseAsync()
    {
        return SaveProgressAsync();
    }

    //更新通用进度条；分页模式使用页码替代百分比文本。
    private void UpdateProgressDisplay()
    {
        ReadingProgressBar.Value = _progress;
        if (!IsPagedReader)
        {
            ReadingProgressText.Text = $"{_progress:P0}";
        }
    }

    //嵌入主窗口模式提供返回导航。
    private void ReaderBackButton_Click(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
    }

    //阅读器宿主标题遵循统一最大长度并用省略号截断。
    private static string TruncateTitle(string title)
    {
        return title.Length <= MaxTitleBarSubtitleLength
            ? title
            : string.Concat(title.AsSpan(0, MaxTitleBarSubtitleLength - 1), "…");
    }

    //只在页面仍附着 XamlRoot 时显示阅读错误。
    private async Task ShowErrorAsync(string message)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = GetString("ReaderPage_ContentDialog_ReadError_Title"),
            Content = message,
            CloseButtonText = GetString("ReaderPage_ContentDialog_ReadError_CloseButtonText")
        };
        await dialog.ShowAsync();
    }

    //从资源文件读取当前语言的阅读器文案。
    private string GetString(string resourceKey)
    {
        return _resourceLoader.GetString(resourceKey);
    }

    //解析历史进度字符串并限制有效范围。
    private static double ParseProgress(string? value)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var progress)
            ? Math.Clamp(progress, 0, 1)
            : 0;
    }

    //用固定精度和不变区域格式存储进度，避免本地小数符号差异。
    private static string FormatProgress(double progress)
    {
        return progress.ToString("0.########", CultureInfo.InvariantCulture);
    }

    //从授权目录只读加载文本，并根据 BOM 探测常见编码。
    private async Task<string> ReadTextAsync(Book book)
    {
        var file = await _folderAccessService.TryGetFileAsync(book.SourceAccessToken, book.RelativePath);
        if (file is null)
        {
            throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
        }

        await using var stream = await file.OpenStreamForReadAsync();
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream);
        var bytes = memoryStream.ToArray();
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        //优先处理带 BOM 的 UTF-8、UTF-32 和 UTF-16 文件。
        if (HasPrefix(bytes, 0xEF, 0xBB, 0xBF))
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (HasPrefix(bytes, 0xFF, 0xFE, 0x00, 0x00))
        {
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        }

        if (HasPrefix(bytes, 0xFE, 0xFF))
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (HasPrefix(bytes, 0xFF, 0xFE))
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        //没有 BOM 时严格尝试 UTF-8，非法序列再回退系统默认编码。
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Default.GetString(bytes);
        }
    }

    //检查字节数组是否以指定 BOM 字节序列开头。
    private static bool HasPrefix(byte[] bytes, params byte[] prefix)
    {
        //短于 BOM 长度的数据不可能匹配。
        if (bytes.Length < prefix.Length)
        {
            return false;
        }

        //逐字节比较，避免对空文本或短文件进行越界读取。
        for (var index = 0; index < prefix.Length; index++)
        {
            if (bytes[index] != prefix[index])
            {
                return false;
            }
        }

        return true;
    }
}