using CommunityToolkit.Mvvm.ComponentModel;
using new_project.Models;
using new_project.Services;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Windows.Storage;

namespace new_project.ViewModels;

public partial class ListPageViewModel : ObservableObject
{
    //列表页面通过应用级 BooksViewModel 共享书单数据与操作。
    private readonly BooksViewModel _libraryViewModel;

    //直接暴露共享集合供列表绑定，不创建第二份状态副本。
    public ObservableCollection<BookList> BookLists => _libraryViewModel.BookLists;

    //页面空状态所需的书单数量状态。
    [ObservableProperty]
    public partial bool HasBookLists { get; set; }

    //订阅共享状态变化，保持页面空状态与加载状态同步。
    public ListPageViewModel(BooksViewModel libraryViewModel)
    {
        _libraryViewModel = libraryViewModel;
        _libraryViewModel.PropertyChanged += LibraryViewModel_PropertyChanged;
        _libraryViewModel.BookLists.CollectionChanged += BookLists_CollectionChanged;
        UpdateState();
    }

    //将页面加载请求委托给共享书库。
    public Task LoadAsync()
    {
        return _libraryViewModel.LoadAsync();
    }

    //重新扫描已有书单文件夹。
    public Task RefreshAsync()
    {
        return _libraryViewModel.RefreshBookListsAsync();
    }

    //将用户选择目录的扫描工作交给书库层。
    public Task<IReadOnlyList<BookScanResult>> ScanBookListAsync(
        StorageFolder folder,
        string futureAccessToken)
    {
        return _libraryViewModel.ScanBookListAsync(folder, futureAccessToken);
    }

    //确认导入后由共享书库持久化扫描结果。
    public Task<BookList> ImportBookListAsync(
        StorageFolder folder,
        string futureAccessToken,
        IReadOnlyList<BookScanResult> scanResults)
    {
        return _libraryViewModel.ImportBookListAsync(folder, futureAccessToken, scanResults);
    }

    //转发书单重命名操作。
    public Task RenameAsync(BookList bookList, string listName)
    {
        return _libraryViewModel.RenameBookListAsync(bookList, listName);
    }

    //转发书单删除操作及关联缓存清理。
    public Task DeleteAsync(BookList bookList)
    {
        return _libraryViewModel.DeleteBookListAsync(bookList);
    }

    //加载状态或书单数量变化时更新页面状态。
    private void LibraryViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BooksViewModel.HasBookLists) or nameof(BooksViewModel.IsLoading))
        {
            UpdateState();
        }
    }

    //集合变更会影响列表空状态。
    private void BookLists_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        UpdateState();
    }

    //根据共享书单集合计算空状态标记。
    private void UpdateState()
    {
        HasBookLists = BookLists.Count > 0;
    }
}