using CommunityToolkit.Mvvm.ComponentModel;
using new_project.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace new_project.ViewModels;

public enum HomePageSortMode
{
    //按最近阅读优先，尚未打开的书籍排在后面。
    LastRead,
    //按添加时间由新到旧排列。
    AddedDescending,
    AddedAscending,
    NameAscending,
    NameDescending
}

public partial class HomePageViewModel : ObservableObject
{
    //首页筛选和排序基于应用级共享书库。
    private readonly BooksViewModel _libraryViewModel;
    private HomePageSortMode _sortMode = HomePageSortMode.LastRead;
    private string _searchQuery = string.Empty;

    //GridView 绑定的首页显示集合。
    public ObservableCollection<Book> DisplayedBooks { get; } = new();

    public HomePageSortMode SortMode => _sortMode;

    public string SearchQuery => _searchQuery;

    //监听书库完成事件及集合变更，确保首页及时更新。
    public HomePageViewModel(BooksViewModel libraryViewModel)
    {
        _libraryViewModel = libraryViewModel;
        _libraryViewModel.CollectionsUpdated += LibraryViewModel_CollectionsUpdated;
        _libraryViewModel.BookLists.CollectionChanged += LibraryCollections_CollectionChanged;
        _libraryViewModel.Books.CollectionChanged += LibraryCollections_CollectionChanged;
    }

    //重算书单筛选、搜索和排序结果。
    public void Refresh()
    {
        ApplyFiltersAndSort();
    }

    //业务集合事务完成后统一刷新首页。
    private void LibraryViewModel_CollectionsUpdated(object? sender, EventArgs e)
    {
        Refresh();
    }

    //忽略批量同步中的中间通知，防止连续重排列表。
    private void LibraryCollections_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!_libraryViewModel.IsUpdatingCollections)
        {
            Refresh();
        }
    }

    //更新搜索条件并立即应用于当前可见书单。
    public void SetSearchQuery(string? query)
    {
        _searchQuery = query?.Trim() ?? string.Empty;
        ApplyFiltersAndSort();
    }

    //选择新的排序策略并通知绑定属性。
    public void SetSortMode(HomePageSortMode sortMode)
    {
        _sortMode = sortMode;
        OnPropertyChanged(nameof(SortMode));
        ApplyFiltersAndSort();
    }

    //书单可见状态已写入共享模型后重新应用聚合筛选。
    public void RefreshBookListVisibility() => ApplyFiltersAndSort();

    //把多个可见书单中的书籍合并去重后，再套用搜索和排序。
    private void ApplyFiltersAndSort()
    {
        IEnumerable<Book> books = _libraryViewModel.Books;
        //仅当存在隐藏书单时才构造可见书籍 ID 集合。
        if (_libraryViewModel.BookLists.Any(bookList => !bookList.IsVisibility))
        {
            var selectedBookIds = _libraryViewModel.BookLists
                .Where(bookList => bookList.IsVisibility)
                .SelectMany(bookList => bookList.Books)
                .Select(book => book.Id)
                .ToHashSet();
            books = books.Where(book => selectedBookIds.Contains(book.Id));
        }

        if (_searchQuery.Length > 0)
        {
            books = books.Where(book => book.Title.Contains(_searchQuery, StringComparison.CurrentCultureIgnoreCase));
        }

        //排序只影响显示顺序，不改动数据库顺序或书籍属性。
        books = _sortMode switch
        {
            HomePageSortMode.AddedDescending => books
                .OrderByDescending(book => book.DateAdded)
                .ThenBy(book => book.Title, StringComparer.CurrentCultureIgnoreCase),
            HomePageSortMode.AddedAscending => books
                .OrderBy(book => book.DateAdded)
                .ThenBy(book => book.Title, StringComparer.CurrentCultureIgnoreCase),
            HomePageSortMode.NameAscending => books
                .OrderBy(book => book.Title, StringComparer.CurrentCultureIgnoreCase),
            HomePageSortMode.NameDescending => books
                .OrderByDescending(book => book.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => books
                .OrderByDescending(book => book.DateLastOpened ?? DateTimeOffset.MinValue)
                .ThenByDescending(book => book.DateAdded)
        };

        //先移除不再符合条件的书，再按目标顺序做必要的插入或移动。
        var desiredBooks = books.ToArray();
        var desiredBookIds = desiredBooks
            .Select(book => book.Id)
            .ToHashSet();

        for (var index = DisplayedBooks.Count - 1; index >= 0; index--)
        {
            if (!desiredBookIds.Contains(DisplayedBooks[index].Id))
            {
                DisplayedBooks.RemoveAt(index);
            }
        }

        for (var index = 0; index < desiredBooks.Length; index++)
        {
            var book = desiredBooks[index];
            if (index < DisplayedBooks.Count && DisplayedBooks[index].Id == book.Id)
            {
                continue;
            }

            var existingIndex = -1;
            for (var searchIndex = index + 1; searchIndex < DisplayedBooks.Count; searchIndex++)
            {
                if (DisplayedBooks[searchIndex].Id == book.Id)
                {
                    existingIndex = searchIndex;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                DisplayedBooks.Insert(index, book);
            }
            else
            {
                DisplayedBooks.Move(existingIndex, index);
            }
        }

    }
}
