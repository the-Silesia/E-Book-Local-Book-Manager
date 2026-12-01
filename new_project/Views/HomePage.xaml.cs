using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using new_project.Models;
using new_project.Services;
using new_project.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Storage.Pickers;
using WinRT.Interop;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace new_project.Views
{
    /// <summary>
    /// An empty page that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class HomePage : Page, IBookSearchPage
    {
        //首页书籍与书单使用 App 持有的共享业务状态。
        private BooksViewModel ViewModel => App.LibraryViewModel;
        //仅管理首页搜索、排序和显示集合的页面投影。
        private HomePageViewModel HomeViewModel { get; }
        //文件夹授权与本地化提示由页面事件处理器复用。
        private readonly FolderAccessService _folderAccessService = new();
        private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();

        //初始化页面绑定，并将首页网格绑定到专用投影 ViewModel。
        public HomePage()
        {
            InitializeComponent();
            DataContext = ViewModel;
            HomeViewModel = new HomePageViewModel(ViewModel);
            BookGridView.DataContext = HomeViewModel;
        }

        //主窗口搜索框通过此契约更新首页查询。
        public void SetBookSearchQuery(string? query)
        {
            HomeViewModel.SetSearchQuery(query);
            UpdateViewState();
        }

        //首次进入时加载书库，之后重新应用当前筛选并刷新书单菜单。
        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            try
            {
                var alreadyLoaded = ViewModel.HasLoaded;
                if (!alreadyLoaded)
                {
                    await ViewModel.LoadAsync();
                }

                if (alreadyLoaded)
                {
                    HomeViewModel.Refresh();
                }

                BuildBookListFilterMenu();
                UpdateViewState();
            }
            catch (Exception exception)
            {
                await ShowErrorAsync(exception.Message);
            }
        }

        //选择文件夹、扫描并确认后导入为一个 BookList。
        private async void HomePageImportButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.CurrentWindow is null)
            {
                return;
            }

            //FolderPicker 在 WinUI 桌面应用中需要初始化所属窗口句柄。
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.CurrentWindow));

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
            {
                return;
            }

            try
            {
                var futureAccessToken = _folderAccessService.AddToFutureAccessList(folder);
                var scanResults = await ScanFolderAsync(folder, futureAccessToken);
                if (scanResults is null)
                {
                    return;
                }

                //将扫描结果交给用户确认后才持久化导入。
                var resultDialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = GetString("HomePage_ContentDialog_ScanResult_Title"),
                    Content = string.Format(
                        GetString("HomePage_ContentDialog_ScanResult_Content"),
                        scanResults.Count),
                    PrimaryButtonText = GetString("HomePage_ContentDialog_ScanResult_PrimaryButtonText"),
                    CloseButtonText = GetString("HomePage_ContentDialog_ScanResult_CloseButtonText"),
                    DefaultButton = ContentDialogButton.Primary
                };

                if (await resultDialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                await ViewModel.ImportBookListAsync(folder, futureAccessToken, scanResults);
                BuildBookListFilterMenu();
                UpdateViewState();
            }
            catch (Exception exception)
            {
                await ShowErrorAsync(exception.Message);
            }
        }

        //显示非阻塞进度对话框，并保证扫描结束时关闭对话框。
        private async Task<IReadOnlyList<BookScanResult>?> ScanFolderAsync(
            Windows.Storage.StorageFolder folder,
            string futureAccessToken)
        {
            //无 XamlRoot 时不能显示对话框，直接取消扫描界面流程。
            if (XamlRoot is null)
            {
                return null;
            }

            var progressBar = new ProgressBar
            {
                IsIndeterminate = true,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var progressDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = GetString("HomePage_ContentDialog_ScanProgress_Title"),
                Content = progressBar,
                IsPrimaryButtonEnabled = false,
                IsSecondaryButtonEnabled = false
            };

            var scanTask = ViewModel.ScanBookListAsync(folder, futureAccessToken);
            var showTask = progressDialog.ShowAsync().AsTask();
            try
            {
                return await scanTask;
            }
            finally
            {
                if (progressDialog.XamlRoot is not null)
                {
                    progressDialog.Hide();
                }

                await showTask;
            }
        }

            //刷新入口重新扫描已经授权的所有书单。
        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ViewModel.RefreshBookListsAsync();
                BuildBookListFilterMenu();
                UpdateViewState();
            }
            catch (Exception exception)
            {
                await ShowErrorAsync(exception.Message);
            }
        }

        //点击书籍卡片后交由当前应用窗口选择阅读器打开方式。
        private void BookGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is Book book)
            {
                if (App.CurrentWindow is MainWindow mainWindow)
                {
                    mainWindow.OpenBook(book);
                }
            }
        }

        //收藏变更通过共享 ViewModel 先写数据库再更新模型状态。
        private async void FavoriteButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.DataContext is not Book book)
            {
                return;
            }

            try
            {
                await ViewModel.SetFavoriteAsync(book, !book.IsFavorite);
            }
            catch (Exception exception)
            {
                await ShowErrorAsync(exception.Message);
            }
        }

        //菜单 Tag 转换为枚举后交由首页投影应用排序。
        private void SortMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioMenuFlyoutItem { Tag: string tag }
                && Enum.TryParse<HomePageSortMode>(tag, out var sortMode))
            {
                HomeViewModel.SetSortMode(sortMode);
            }
        }

        //单项或全选变化持久化到书单可见属性，再刷新菜单状态。
        private async void BookListFilterItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleMenuFlyoutItem item)
            {
                return;
            }

            try
            {
                if (item.Tag is int bookListId)
                {
                    var bookList = ViewModel.BookLists.FirstOrDefault(candidate => candidate.Id == bookListId);
                    if (bookList is null)
                    {
                        return;
                    }

                    await ViewModel.SetBookListVisibilityAsync(bookList, item.IsChecked);
                    HomeViewModel.RefreshBookListVisibility();
                    UpdateAllBookListsFilterItem();
                }
                else
                {
                    await ViewModel.SetAllBookListsVisibilityAsync(item.IsChecked);
                    HomeViewModel.RefreshBookListVisibility();
                    UpdateBookListFilterItemStates();
                }
            }
            catch (Exception exception)
            {
                item.IsChecked = item.Tag is int id
                    ? ViewModel.BookLists.FirstOrDefault(bookList => bookList.Id == id)?.IsVisibility ?? !item.IsChecked
                    : ViewModel.BookLists.All(bookList => bookList.IsVisibility);
                await ShowErrorAsync(exception.Message);
            }
        }

        //根据书库是否为空和是否存在书单切换空状态及工具栏。
        private void UpdateViewState()
        {
            var hasBooks = ViewModel.Books.Count > 0;
            var hasBookLists = ViewModel.BookLists.Count > 0;
            HomePage_nullContent_Info.Visibility = hasBooks ? Visibility.Collapsed : Visibility.Visible;
            HomePageCommandBar.Visibility = hasBookLists ? Visibility.Visible : Visibility.Collapsed;
            HomePageContent.Visibility = hasBooks ? Visibility.Visible : Visibility.Collapsed;
        }

        //根据持久化的 IsVisibility 属性构建书单筛选菜单。
        private void BuildBookListFilterMenu()
        {
            if (BookmarksButton.Flyout is not MenuFlyout menuFlyout)
            {
                return;
            }

            var bookListIds = ViewModel.BookLists.Select(bookList => bookList.Id).ToHashSet();
            var visibleBookListCount = ViewModel.BookLists.Count(bookList => bookList.IsVisibility);

            menuFlyout.Items.Clear();
            var allItem = new ToggleMenuFlyoutItem
            {
                Text = GetString("HomePage_BookListFilter_All_Text"),
                IsChecked = bookListIds.Count > 0 && visibleBookListCount == bookListIds.Count
            };
            allItem.Click += BookListFilterItem_Click;
            menuFlyout.Items.Add(allItem);

            foreach (var bookList in ViewModel.BookLists.OrderBy(bookList => bookList.ListName, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = new ToggleMenuFlyoutItem
                {
                    Text = bookList.ListName,
                    Tag = bookList.Id,
                    IsChecked = bookList.IsVisibility
                };
                item.Click += BookListFilterItem_Click;
                menuFlyout.Items.Add(item);
            }
        }

        //单项勾选变化后重新计算“全部”菜单项状态。
        private void UpdateAllBookListsFilterItem()
        {
            if (BookmarksButton.Flyout is not MenuFlyout menuFlyout)
            {
                return;
            }

            var allItem = menuFlyout.Items.OfType<ToggleMenuFlyoutItem>().FirstOrDefault(item => item.Tag is null);
            if (allItem is not null)
            {
                allItem.IsChecked = ViewModel.BookLists.Count > 0
                && ViewModel.BookLists.All(bookList => bookList.IsVisibility);
            }
        }

        //全选变化后将各菜单项恢复为模型中的持久化状态。
        private void UpdateBookListFilterItemStates()
        {
            if (BookmarksButton.Flyout is not MenuFlyout menuFlyout)
            {
                return;
            }

            foreach (var item in menuFlyout.Items.OfType<ToggleMenuFlyoutItem>())
            {
                if (item.Tag is int bookListId)
                {
                    item.IsChecked = ViewModel.BookLists
                        .FirstOrDefault(bookList => bookList.Id == bookListId)?.IsVisibility ?? false;
                }
            }

            UpdateAllBookListsFilterItem();
        }

        //使用页面资源显示统一的扫描、导入和操作错误。
        private async Task ShowErrorAsync(string message)
        {
            if (XamlRoot is null)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = GetString("HomePage_ContentDialog_ImportError_Title"),
                Content = message,
                CloseButtonText = GetString("HomePage_ContentDialog_ImportError_CloseButtonText")
            };
            await dialog.ShowAsync();
        }

        //读取当前语言对应的字符串资源。
        private string GetString(string resourceKey)
        {
            return _resourceLoader.GetString(resourceKey);
        }


    }
}
