using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using new_project.Models;
using new_project.ViewModels;
using System;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;

namespace new_project.Views;

public sealed partial class FavoritePage : Page, IBookSearchPage
{
    //书籍状态使用应用级共享模型，收藏筛选由页面 ViewModel 维护。
    private BooksViewModel ViewModel => App.LibraryViewModel;
    private FavoritePageViewModel FavoriteViewModel { get; }
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();

    //初始化收藏投影和空状态事件。
    public FavoritePage()
    {
        InitializeComponent();
        FavoriteViewModel = new FavoritePageViewModel(ViewModel);
        FavoriteViewModel.FavoritesUpdated += FavoriteViewModel_FavoritesUpdated;
        FavoriteGridView.DataContext = FavoriteViewModel;
    }

    //主窗口搜索框查询通过接口传递到收藏投影。
    public void SetBookSearchQuery(string? query)
    {
        FavoriteViewModel.SetSearchQuery(query);
        UpdateViewState();
    }

    //页面导航回来时重新检查收藏空状态。
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        UpdateViewState();
    }

    //点击收藏卡片后通过主窗口打开书籍。
    private void FavoriteGridView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Book book)
        {
            if (App.CurrentWindow is MainWindow mainWindow)
            {
                mainWindow.OpenBook(book);
            }
        }
    }

    //取消收藏由共享 ViewModel 先写入数据库，再更新收藏投影。
    private async void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not Book book)
        {
            return;
        }

        try
        {
            await ViewModel.SetFavoriteAsync(book, false);
            UpdateViewState();
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception.Message);
        }
    }

    //空状态提示覆盖列表容器，避免容器折叠影响移除动画。
    private void UpdateViewState()
    {
        var hasFavorites = FavoriteViewModel.FavoriteBooks.Count > 0;
        FavoritePage_nullContent_Info.Visibility = hasFavorites
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    //投影增删结束后更新页面空状态提示。
    private void FavoriteViewModel_FavoritesUpdated(object? sender, EventArgs e)
    {
        UpdateViewState();
    }

    //使用本地化资源展示收藏操作错误。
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

    //从资源加载当前语言文案。
    private string GetString(string resourceKey)
    {
        return _resourceLoader.GetString(resourceKey);
    }
}
