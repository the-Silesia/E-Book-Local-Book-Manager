using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace new_project.Models;

public partial class BookList : ObservableObject
{
    //数据库中的书单主键，用于关联书籍和持久化显示状态。
    public int Id { get; set; }

    //当前书单包含的书籍；集合变更时同步更新书籍数量通知。
    public ObservableCollection<Book> Books { get; } = new();
    //用户可编辑的书单名称，通过 ObservableObject 通知界面刷新。
    [ObservableProperty]
    public partial string ListName { get; set; }
    //是否在首页参与书籍展示；该值由数据库持久化。
    [ObservableProperty]
    public partial bool IsVisibility { get; set; }
    //书单中当前关联的书籍数量。
    //供列表页面绑定显示；具体数值在 Books 集合变化时发出属性通知。
    public int BookNum => Books.Count;
    //添加书单时授权访问的源文件夹路径，不移动或修改用户源文件。
    public string BookListPath { get; set; }
    //用于恢复对源文件夹的访问权限，可能因旧数据或授权失效而为空。
    public string? FutureAccessToken { get; set; }

    //创建书单时设置基础信息，并默认在首页显示该书单。
    public BookList(string path, string name)
    {
        BookListPath = path;
        ListName = name;
        IsVisibility = true;
        //监听集合变化，确保 BookNum 的绑定值及时更新。
        Books.CollectionChanged += Books_CollectionChanged;
    }

    //集合项目增删或重排后通知界面重新读取书籍数量。
    private void Books_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(BookNum));
    }
}