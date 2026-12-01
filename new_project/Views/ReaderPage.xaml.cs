using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Web.WebView2.Core;
using new_project.Models;
using new_project.Services;
using new_project.ViewModels;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Storage.Streams;

namespace new_project.Views;

public sealed partial class ReaderPage : Page
{
    //页面仅保留 WinUI 生命周期、控件桥接及窗口宿主交互。
    private const int MaxTitleBarSubtitleLength = 40;
    private DispatcherQueueTimer? _saveTimer;
    private DispatcherQueueTimer? _txtProgressRestoreTimer;
    private int _txtProgressRestoreAttempts;
    private bool _isTxtProgressRestorePending;
    private bool _isRestoringProgress;
    private bool _isTextReader;
    private ScrollViewer? _txtScrollViewer;
    private bool _isRestoringTxtView;
    private bool _isInitializingTxtOptions = true;
    private bool _isEpubWebViewReady;
    private bool _isEpubBookReady;
    private bool _isEpubChapterLoadFailed;
    private bool _isEpubTocNavigationPending;
    private bool _isEpubProgressRestorePending;
    private bool _isUpdatingEpubTocSelection;
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();
    private IReaderHost? _readerHost;

    public ReaderPageViewModel ViewModel { get; } = new();
    public string TxtFullScreenLabel => GetString("ReaderPage_Txt_FullScreen_Label");
    public string TxtFontFamilyLabel => GetString("ReaderPage_Txt_FontFamily_Label");
    public string TxtFontSizeLabel => GetString("ReaderPage_Txt_FontSize_Label");
    public string TxtLineSpacingLabel => GetString("ReaderPage_Txt_LineSpacing_Label");

    //创建进度保存定时器并订阅其节流回调。
    public ReaderPage()
    {
        InitializeComponent();
        InitializeTxtReadingOptions();
        _isInitializingTxtOptions = false;
        _saveTimer = DispatcherQueue.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(500);
        _saveTimer.Tick += SaveTimer_Tick;
        _txtProgressRestoreTimer = DispatcherQueue.CreateTimer();
        _txtProgressRestoreTimer.Interval = TimeSpan.FromMilliseconds(100);
        _txtProgressRestoreTimer.Tick += TxtProgressRestoreTimer_Tick;
    }

    //导航进入时校验参数、加载书籍、恢复位置并记录打开时间。
    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _txtProgressRestoreTimer?.Stop();
        _txtProgressRestoreAttempts = 0;
        _isTxtProgressRestorePending = false;
        _isRestoringProgress = false;
        _isEpubChapterLoadFailed = false;
        _isEpubBookReady = false;
        _isEpubTocNavigationPending = false;
        _isEpubProgressRestorePending = false;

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
            var book = await ViewModel.LoadBookAsync(bookId);
            //书籍已删除时提示用户并返回前一页。
            if (book is null)
            {
                await ShowErrorAsync(GetString("ReaderPage_Error_BookNotFound"));
                Frame?.GoBack();
                return;
            }

            //ViewModel 加载内容并更新进度；页面负责宿主标题和模式控件。
            _readerHost.SetReaderTitle(book.Title);
            _readerHost.ExitReaderFullscreen();
            ApplyReaderMode(book);
            if (ViewModel.IsEpubReader)
            {
                _isEpubBookReady = true;
                NavigateToCurrentEpubChapter();
                UpdateEpubSidebarVisibility();
            }
            else if (ViewModel.IsPagedReader)
            {
                await DisplayCurrentPageAsync();
                UpdatePageNumberDisplay();
            }
            else
            {
                StartTxtProgressRestore();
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
        _saveTimer?.Stop();
        _txtProgressRestoreTimer?.Stop();
        _isRestoringProgress = false;
        await FlushProgressAsync();
        _readerHost?.SetReaderTitle(null);
        _readerHost?.ExitReaderFullscreen();
        _isEpubBookReady = false;
        ViewModel.DisposeContent();
        base.OnNavigatedFrom(e);
    }

    private void ApplyReaderMode(Book book)
    {
        _isTextReader = book.Format == BookFormat.Text;
        ReaderPage_TxtModeGrid.Visibility = _isTextReader ? Visibility.Visible : Visibility.Collapsed;
        ReaderPage_ImageModeGrid.Visibility = _isTextReader ? Visibility.Collapsed : Visibility.Visible;
        ReaderPage_EpubModeGrid.Visibility = ViewModel.IsEpubReader ? Visibility.Visible : Visibility.Collapsed;
        PagedReaderPanel.Visibility = ViewModel.IsPagedReader ? Visibility.Visible : Visibility.Collapsed;
        PreviousPageButton.Visibility = ViewModel.IsPagedReader ? Visibility.Visible : Visibility.Collapsed;
        NextPageButton.Visibility = ViewModel.IsPagedReader ? Visibility.Visible : Visibility.Collapsed;
        PageNumberBox.Visibility = ViewModel.IsPagedReader ? Visibility.Visible : Visibility.Collapsed;
        PageCountText.Visibility = ViewModel.IsPagedReader ? Visibility.Visible : Visibility.Collapsed;
        ReadingProgressText.Visibility = Visibility.Collapsed;
    }

    private async Task DisplayCurrentPageAsync()
    {
        if (ViewModel.CurrentPageImage is null)
        {
            return;
        }

        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(ViewModel.CurrentPageImage);
        await writer.StoreAsync();
        await writer.FlushAsync();
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        PagedReaderImage.Source = bitmap;
        PreviousPageButton.IsEnabled = ViewModel.CurrentPageIndex > 0;
        NextPageButton.IsEnabled = ViewModel.CurrentPageIndex < ViewModel.PageCount - 1;
        ReadingProgressBar.Value = ViewModel.Progress;
    }

    private void UpdatePageNumberDisplay()
    {
        PageNumberBox.Minimum = 1;
        PageNumberBox.Maximum = ViewModel.PageCount;
        PageNumberBox.Value = ViewModel.CurrentPageIndex + 1;
        PageCountText.Text = string.Format(GetString("ReaderPage_PageCount"), ViewModel.PageCount);
    }

    //UI 输入仅转换为分页方向，边界检查和进度更新交由 ViewModel。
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

    //让 ViewModel 校验页码；无效输入时还原控件显示。
    private async Task CommitPageNumberAsync()
    {
        if (!ViewModel.IsPagedReader)
        {
            return;
        }

        if (await ViewModel.SetPageNumberAsync(PageNumberBox.Value))
        {
            await DisplayCurrentPageAsync();
        }

        UpdatePageNumberDisplay();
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
        if (!ViewModel.IsPagedReader)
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
        if (!ViewModel.IsPagedReader)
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

    private void TxtFullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_readerHost is null)
        {
            return;
        }

        var isFullScreen = _readerHost.ToggleReaderFullscreen();
        TxtFullScreenIcon.Glyph = isFullScreen ? "\uE73F" : "\uE740";
    }

    private async void TxtFontFamilyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializingTxtOptions && TxtFontFamilyComboBox.SelectedValue is string fontFamilyName)
        {
            await ViewModel.SetTxtFontFamilyAsync(fontFamilyName);
        }
    }

    private async void TxtFontSizeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializingTxtOptions
            && double.TryParse(TxtFontSizeComboBox.SelectedValue?.ToString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var fontSize))
        {
            await ViewModel.SetTxtFontSizeAsync(fontSize);
        }
    }

    private async void TxtLineSpacingComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializingTxtOptions
            && double.TryParse(TxtLineSpacingComboBox.SelectedValue?.ToString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var lineSpacing))
        {
            await ViewModel.SetTxtLineSpacingAsync(lineSpacing);
        }
    }

    private void InitializeTxtReadingOptions()
    {
        _isInitializingTxtOptions = true;
        TxtFontFamilyComboBox.SelectedValue = ViewModel.TxtFontFamilyName;
        TxtFontSizeComboBox.SelectedValue = FindOptionTag(TxtFontSizeComboBox, ViewModel.TxtFontSize);
        TxtLineSpacingComboBox.SelectedValue = FindOptionTag(TxtLineSpacingComboBox, ViewModel.TxtLineSpacing);
        _isInitializingTxtOptions = false;
    }

    private static object? FindOptionTag(ComboBox comboBox, double value)
    {
        foreach (var item in comboBox.Items)
        {
            if (item is ComboBoxItem option
                && double.TryParse(option.Tag?.ToString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var optionValue)
                && optionValue == value)
            {
                return option.Tag;
            }
        }

        return null;
    }

    private void TxtHeadingListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtHeadingListView.SelectedItem is not ReaderTextParagraph heading)
        {
            return;
        }

        ViewModel.SelectedHeading = heading;
        _isRestoringTxtView = true;
        TxtParagraphListView.ScrollIntoView(heading, ScrollIntoViewAlignment.Leading);
        DispatcherQueue.TryEnqueue(() => _isRestoringTxtView = false);
    }

    private void TxtParagraphListView_Loaded(object sender, RoutedEventArgs e)
    {
        AttachTxtScrollViewer();
        StartTxtProgressRestore();
    }

    private void StartTxtProgressRestore()
    {
        if (!_isTextReader || ViewModel.CurrentBook is null)
        {
            return;
        }

        _isTxtProgressRestorePending = true;
        _txtProgressRestoreAttempts = 0;
        _txtProgressRestoreTimer?.Stop();
        _txtProgressRestoreTimer?.Start();
    }

    private void TxtProgressRestoreTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        AttachTxtScrollViewer();
        if (_txtScrollViewer is not null && (!_isTxtProgressRestorePending || _txtScrollViewer.ScrollableHeight > 0))
        {
            _txtProgressRestoreTimer?.Stop();
            if (_isTxtProgressRestorePending)
            {
                _isTxtProgressRestorePending = false;
                ApplySavedProgress();
            }

            return;
        }

        if (++_txtProgressRestoreAttempts >= 30)
        {
            _txtProgressRestoreTimer?.Stop();
        }
    }

    private void AttachTxtScrollViewer()
    {
        var scrollViewer = FindDescendant<ScrollViewer>(TxtParagraphListView);
        if (scrollViewer is null || ReferenceEquals(scrollViewer, _txtScrollViewer))
        {
            return;
        }

        if (_txtScrollViewer is not null)
        {
            _txtScrollViewer.ViewChanged -= ReaderScrollViewer_ViewChanged;
        }

        _txtScrollViewer = scrollViewer;
        _txtScrollViewer.ViewChanged += ReaderScrollViewer_ViewChanged;
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        var childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < childCount; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            var descendant = FindDescendant<T>(child);
            if (descendant is not null)
            {
                return descendant;
            }
        }

        return null;
    }

    //左右方向键和空格支持分页，输入页码时不拦截键盘事件。
    private async void ReaderPageKeyboardAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        //文本模式或页码输入焦点状态下保留键盘默认行为。
        if (!ViewModel.IsPagedReader || PageNumberBox.FocusState != FocusState.Unfocused)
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
        if (await ViewModel.NavigatePageAsync(direction))
        {
            await DisplayCurrentPageAsync();
            UpdatePageNumberDisplay();
        }
    }

    //文本滚动时更新进度并重启定时器合并短时间内的连续事件。
    private void ReaderScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isRestoringProgress)
        {
            if (!e.IsIntermediate)
            {
                _isRestoringProgress = false;
            }

            return;
        }

        //恢复进度、书籍未加载或分页模式下不计算滚动进度。
        if (_isRestoringTxtView || ViewModel.CurrentBook is null || ViewModel.IsPagedReader)
        {
            return;
        }

        var scrollViewer = sender as ScrollViewer ?? _txtScrollViewer;
        if (scrollViewer is null)
        {
            return;
        }

        var progress = scrollViewer.ScrollableHeight <= 0
            ? 0
            : Math.Clamp(scrollViewer.VerticalOffset / scrollViewer.ScrollableHeight, 0, 1);
        ViewModel.SetScrollProgress(progress);
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    //节流定时器触发后停止自身并保存当前进度。
    private async void SaveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        _saveTimer?.Stop();
        await FlushProgressAsync();
    }

    private async Task FlushProgressAsync()
    {
        if (ViewModel.CurrentBook?.Format == BookFormat.Epub && _isEpubWebViewReady)
        {
            await ViewModel.SaveEpubProgressAsync();
            return;
        }

        if (ViewModel.CurrentBook?.Format == BookFormat.Text)
        {
            var progress = _txtScrollViewer?.ScrollableHeight > 0
                ? Math.Clamp(_txtScrollViewer.VerticalOffset / _txtScrollViewer.ScrollableHeight, 0, 1)
                : 0;
            await ViewModel.SaveTextProgressAsync(progress);
            return;
        }

        await ViewModel.SaveProgressAsync();
    }

    private async void EpubWebView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isEpubWebViewReady)
        {
            return;
        }

        try
        {
            await EpubWebView.EnsureCoreWebView2Async();
            var core = EpubWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.AddWebResourceRequestedFilter("https://reader.epub/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += EpubWebView_WebResourceRequested;
            core.NavigationStarting += EpubWebView_CoreNavigationStarting;
            core.NavigationCompleted += EpubWebView_NavigationCompleted;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            _isEpubWebViewReady = true;
            NavigateToCurrentEpubChapter();
        }
        catch
        {
            _isEpubChapterLoadFailed = true;
            HideEpubSidebar();
        }
    }

    private void EpubWebView_WebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (!ViewModel.IsEpubReader || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, "reader.epub", StringComparison.OrdinalIgnoreCase))
        {
            args.Response = sender.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            return;
        }

        var resource = ViewModel.ReadEpubResource(args.Request.Uri);
        if (resource is null)
        {
            if (ViewModel.TryGetEpubChapterLocation(args.Request.Uri, out _, out _))
            {
                _isEpubChapterLoadFailed = true;
                HideEpubSidebar();
            }

            args.Response = sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }

        var contentType = resource.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || resource.ContentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            ? $"{resource.ContentType}; charset=utf-8"
            : resource.ContentType;
        args.Response = sender.Environment.CreateWebResourceResponse(
            new MemoryStream(resource.Content, writable: false).AsRandomAccessStream(),
            200,
            "OK",
            $"Content-Type: {contentType}\r\nX-Content-Type-Options: nosniff");
    }

    private void EpubWebView_CoreNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!ViewModel.TryGetEpubChapterLocation(args.Uri, out var chapterIndex, out var fragment))
        {
            args.Cancel = true;
            return;
        }

        ViewModel.UpdateEpubProgress(new EpubProgress(chapterIndex, 0, fragment));
        _isEpubChapterLoadFailed = false;
        if (!_isEpubProgressRestorePending)
        {
            _isEpubTocNavigationPending = false;
        }
        SyncEpubTocSelection();
    }

    private async void EpubWebView_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _isEpubTocNavigationPending = false;
        _isEpubProgressRestorePending = false;
        if (!args.IsSuccess)
        {
            _isEpubChapterLoadFailed = true;
            HideEpubSidebar();
        }
        else
        {
            _isEpubChapterLoadFailed = false;
            await ViewModel.SaveEpubProgressAsync();
            UpdateEpubSidebarVisibility();
        }
    }

    private void EpubWebView_WebMessageReceived(WebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        var progress = ProcessEpubProgressMessage(args.WebMessageAsJson);
        if (progress is not null)
        {
            SyncEpubTocSelection();
        }
    }

    private EpubProgress? ProcessEpubProgressMessage(string json)
    {
        if (_isEpubTocNavigationPending)
        {
            return null;
        }

        try
        {
            var progress = JsonSerializer.Deserialize<EpubProgress>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (progress is null)
            {
                return null;
            }

            if (progress.ChapterIndex != ViewModel.EpubProgress.ChapterIndex)
            {
                return null;
            }

            ViewModel.UpdateEpubProgress(progress);
            SyncEpubTocSelection();
            return ViewModel.EpubProgress;
        }
        catch (JsonException)
        {
            Debug.WriteLine($"Invalid EPUB progress message: {json}");
            return null;
        }
    }

    private async void EpubTocListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not EpubTocItem item)
        {
            return;
        }

        var saveTask = ViewModel.SelectEpubTocItemAsync(item);
        _isEpubTocNavigationPending = true;
        _isEpubProgressRestorePending = false;
        SyncEpubTocSelection();
        if (_isEpubWebViewReady)
        {
            EpubWebView.CoreWebView2.Navigate(ViewModel.GetEpubChapterUri(item.ChapterIndex, item.Fragment));
        }

        await saveTask;
    }

    private void ReaderPage_EpubModeGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateEpubSidebarVisibility();
    }

    private void NavigateToCurrentEpubChapter()
    {
        var chapterUri = ViewModel.CurrentEpubChapterUri;
        if (_isEpubWebViewReady && _isEpubBookReady && chapterUri is not null
            && !string.Equals(EpubWebView.Source?.AbsoluteUri, chapterUri.AbsoluteUri, StringComparison.Ordinal))
        {
            _isEpubProgressRestorePending = true;
            _isEpubTocNavigationPending = true;
            EpubWebView.CoreWebView2.Navigate(chapterUri.AbsoluteUri);
        }
    }

    private void SyncEpubTocSelection()
    {
        _isUpdatingEpubTocSelection = true;
        try
        {
            EpubTocListView.SelectedItem = ViewModel.SelectedEpubTocItem;
            if (EpubTocListView.SelectedItem is not null)
            {
                EpubTocListView.ScrollIntoView(EpubTocListView.SelectedItem);
            }
        }
        finally
        {
            _isUpdatingEpubTocSelection = false;
        }
    }

    private void UpdateEpubSidebarVisibility()
    {
        if (_isEpubChapterLoadFailed || !ViewModel.HasEpubTableOfContents
            || ReaderPage_EpubModeGrid.ActualWidth < 720)
        {
            HideEpubSidebar();
            return;
        }

        EpubSidebarColumn.Width = new GridLength(280);
        EpubTocListView.Visibility = Visibility.Visible;
    }

    private void HideEpubSidebar()
    {
        EpubSidebarColumn.Width = new GridLength(0);
        EpubTocListView.Visibility = Visibility.Collapsed;
    }

    //在文本布局完成后恢复滚动位置，且期间忽略滚动事件。
    private void ApplySavedProgress()
    {
        var scrollViewer = _isTextReader ? _txtScrollViewer : null;
        if (scrollViewer is not null && scrollViewer.ScrollableHeight > 0)
        {
            _isRestoringProgress = true;
            scrollViewer.ChangeView(null, scrollViewer.ScrollableHeight * ViewModel.Progress, null, true);
        }
        else
        {
            _isRestoringProgress = false;
        }
    }

    //独立阅读窗口关闭时调用同一保存实现。
    public Task SaveProgressOnCloseAsync()
    {
        _saveTimer?.Stop();
        return FlushProgressAsync();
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

}