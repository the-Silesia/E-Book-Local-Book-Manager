using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using new_project.Models;
using new_project.Services;
using new_project.ViewModels;
using System;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Storage.Pickers;
using WinRT.Interop;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace new_project.Views;

/// <summary>
/// An empty page that can be used on its own or navigated to within a Frame.
/// </summary>
public sealed partial class ListPage : Page
{
    //页面 ViewModel 委托应用级书库管理共享 BookLists。
    private ListPageViewModel ViewModel { get; }
    //用户选择文件夹时保存可恢复访问的授权令牌。
    private readonly FolderAccessService _folderAccessService = new();
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();
    //右键菜单命令作用于最近一次右键的书单项。
    private BookList? _contextBookList;

    //绑定共享列表并初始化本页空状态。
    public ListPage()
    {
        InitializeComponent();
        ViewModel = new ListPageViewModel(App.LibraryViewModel);
        DataContext = ViewModel;
    }

    //导航返回时重新根据共享集合设置空状态。
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        UpdateViewState();
    }

    //通过 FolderPicker 选择整目录，扫描后确认再导入成书单。
    private async void AddBookListButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.CurrentWindow is null)
        {
            return;
        }

        //选择器需要绑定当前桌面窗口句柄。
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
            //拒绝前保留源目录授权；确认后由 ViewModel 持久化书籍和书单。
            var token = _folderAccessService.AddToFutureAccessList(folder);
            var scanResults = await ViewModel.ScanBookListAsync(folder, token);
            if (await ShowImportConfirmationAsync(scanResults.Count) != ContentDialogResult.Primary)
            {
                return;
            }

            await ViewModel.ImportBookListAsync(folder, token, scanResults);
            UpdateViewState();
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception.Message);
        }
    }

    //记录被右键点击的书单，供上下文菜单操作读取。
    private void BookListItem_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is BookList bookList)
        {
            _contextBookList = bookList;
        }
    }

    //重新扫描所有已保存授权的书单目录。
    private async void RefreshBookListMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteAsync(ViewModel.RefreshAsync);
    }

    //仅在存在当前上下文书单时打开重命名对话框。
    private async void RenameBookListMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_contextBookList is not null)
        {
            await RenameBookListAsync(_contextBookList);
        }
    }

    //删除前显示确认信息，确认后删除业务数据并清理无引用封面。
    private async void DeleteBookListMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_contextBookList is null)
        {
            return;
        }

        var result = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = GetString("ListPage_ContentDialog_Delete_Title"),
            Content = string.Format(
                GetString("ListPage_ContentDialog_Delete_Content"),
                _contextBookList.ListName),
            PrimaryButtonText = GetString("ListPage_ContentDialog_Delete_PrimaryButtonText"),
            CloseButtonText = GetString("ListPage_ContentDialog_Delete_CloseButtonText"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await result.ShowAsync() == ContentDialogResult.Primary)
        {
            await ExecuteAsync(() => ViewModel.DeleteAsync(_contextBookList));
        }
    }

    //通过文本框收集新名称，实际校验和数据库写入由 ViewModel 执行。
    private async Task RenameBookListAsync(BookList bookList)
    {
        var textBox = new TextBox { Text = bookList.ListName };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = GetString("ListPage_ContentDialog_Rename_Title"),
            Content = textBox,
            PrimaryButtonText = GetString("ListPage_ContentDialog_Rename_PrimaryButtonText"),
            CloseButtonText = GetString("ListPage_ContentDialog_Rename_CloseButtonText"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ExecuteAsync(() => ViewModel.RenameAsync(bookList, textBox.Text));
        }
    }

    //显示扫描到的书籍数量，让用户确认是否继续导入。
    private async Task<ContentDialogResult> ShowImportConfirmationAsync(int bookCount)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = GetString("ListPage_ContentDialog_Import_Title"),
            Content = string.Format(GetString("ListPage_ContentDialog_Import_Content"), bookCount),
            PrimaryButtonText = GetString("ListPage_ContentDialog_Import_PrimaryButtonText"),
            CloseButtonText = GetString("ListPage_ContentDialog_Import_CloseButtonText"),
            DefaultButton = ContentDialogButton.Primary
        };
        return await dialog.ShowAsync();
    }

    //统一包装异步书单操作、成功后的状态刷新和错误提示。
    private async Task ExecuteAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            UpdateViewState();
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception.Message);
        }
    }

    //保留空状态 Grid；仅在书单集合变化时切换可见性。
    private void UpdateViewState()
    {
        var hasBookLists = ViewModel.BookLists.Count > 0;
        ListPage_nullContent_Info.Visibility = hasBookLists ? Visibility.Collapsed : Visibility.Visible;
        BookListsView.Visibility = hasBookLists ? Visibility.Visible : Visibility.Collapsed;
    }

    //在页面仍有 XamlRoot 时显示本地化错误对话框。
    private async Task ShowErrorAsync(string message)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = GetString("ListPage_ContentDialog_Error_Title"),
            Content = message,
            CloseButtonText = GetString("ListPage_ContentDialog_Error_CloseButtonText")
        };
        await dialog.ShowAsync();
    }

    //从资源文件读取当前语言文本。
    private string GetString(string resourceKey)
    {
        return _resourceLoader.GetString(resourceKey);
    }
}
