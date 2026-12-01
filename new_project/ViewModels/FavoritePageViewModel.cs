using new_project.Models;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace new_project.ViewModels;

public sealed class FavoritePageViewModel
{
    //收藏页只维护应用共享书籍的可见投影，不复制业务数据。
    private readonly BooksViewModel _booksViewModel;
    private string _searchQuery = string.Empty;

    //绑定到收藏页面的差量集合。
    public ObservableCollection<Book> FavoriteBooks { get; } = new();
    //收藏集合完成同步后通知页面更新空状态。
    public event EventHandler? FavoritesUpdated;

    public string SearchQuery => _searchQuery;

    //监听共享书库变化，并立即构建当前收藏列表。
    public FavoritePageViewModel(BooksViewModel booksViewModel)
    {
        _booksViewModel = booksViewModel;
        _booksViewModel.Books.CollectionChanged += Books_CollectionChanged;
        _booksViewModel.CollectionsUpdated += BooksViewModel_CollectionsUpdated;
        Refresh();
    }

    //根据收藏状态和搜索词同步显示集合，同时保留可复用的项目实例。
    public void Refresh()
    {
        var books = _booksViewModel.Books.ToHashSet();
        var displayed = FavoriteBooks.ToHashSet();

        //跟踪全部书籍的收藏属性，使未收藏项被收藏时也能触发刷新。
        foreach (var removedBook in displayed.Except(books))
        {
            removedBook.PropertyChanged -= Book_PropertyChanged;
        }

        foreach (var book in books.Except(displayed))
        {
            book.PropertyChanged += Book_PropertyChanged;
        }

        var desiredBooks = _booksViewModel.Books
            .Where(book => book.IsFavorite && IsMatch(book))
            .ToArray();
        var desiredBookIds = desiredBooks
            .Select(book => book.Id)
            .ToHashSet();

        //集合差量更新先移除无效项，保证删除通知使用旧索引。
        for (var index = FavoriteBooks.Count - 1; index >= 0; index--)
        {
            if (!desiredBookIds.Contains(FavoriteBooks[index].Id))
            {
                FavoriteBooks.RemoveAt(index);
            }
        }

        //按共享书库顺序插入或移动项目，减少全量重建造成的闪烁。
        for (var index = 0; index < desiredBooks.Length; index++)
        {
            var book = desiredBooks[index];
            if (index < FavoriteBooks.Count && FavoriteBooks[index].Id == book.Id)
            {
                continue;
            }

            var existingIndex = -1;
            for (var searchIndex = index + 1; searchIndex < FavoriteBooks.Count; searchIndex++)
            {
                if (FavoriteBooks[searchIndex].Id == book.Id)
                {
                    existingIndex = searchIndex;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                FavoriteBooks.Insert(index, book);
            }
            else
            {
                FavoriteBooks.Move(existingIndex, index);
            }
        }

        //页面据此刷新空状态，不改变收藏业务数据。
        FavoritesUpdated?.Invoke(this, EventArgs.Empty);
    }

    //规范化搜索条件并重新应用收藏筛选。
    public void SetSearchQuery(string? query)
    {
        _searchQuery = query?.Trim() ?? string.Empty;
        Refresh();
    }

    //收藏页只按标题进行当前区域性、不区分大小写的匹配。
    private bool IsMatch(Book book)
    {
        return _searchQuery.Length == 0
            || book.Title.Contains(_searchQuery, StringComparison.CurrentCultureIgnoreCase);
    }

    //集合被添加/移除时刷新投影；批量同步由完成事件统一处理。
    private void Books_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_booksViewModel.IsUpdatingCollections)
        {
            Refresh();
        }
    }

    //共享集合批量更新结束后重新计算收藏页投影。
    private void BooksViewModel_CollectionsUpdated(object? sender, EventArgs e)
    {
        Refresh();
    }

    //收藏属性变化后刷新；其他属性不影响收藏成员关系。
    private void Book_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Book.IsFavorite) && !_booksViewModel.IsUpdatingCollections)
        {
            Refresh();
        }
    }
}
