using CommunityToolkit.Mvvm.ComponentModel;
using new_project.Models;
using new_project.Models.Repository;
using new_project.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Storage;

namespace new_project.ViewModels;

public partial class BooksViewModel : ObservableObject
{
    //应用级共享书库状态容器；数据库负责业务数据持久化。
    private readonly BookScanner _bookScanner = new();
    //封面在后台生成并写入应用缓存，不触碰源书籍文件。
    private readonly BookCoverService _bookCoverService = new();
    //恢复用户曾授权访问的源目录和文件。
    private readonly FolderAccessService _folderAccessService = new();
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();
    //限制并发封面解码数量，避免导入大量书籍时占满资源。
    private readonly SemaphoreSlim _coverGenerationGate = new(2, 2);
    //串行化导入、刷新和删除操作，避免共享集合与数据库竞争。
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _hasLoaded;

    //应用共享的全部书籍与书单投影。
    public ObservableCollection<Book> Books { get; } = new();
    public ObservableCollection<BookList> BookLists { get; } = new();
    //批量同步集合时抑制页面对中间状态重复刷新。
    public bool IsUpdatingCollections { get; private set; }
    public bool HasLoaded => _hasLoaded;

    //通知各页面数据库与共享集合已完成一次同步。
    public event EventHandler? CollectionsUpdated;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasBooks { get; set; }

    [ObservableProperty]
    public partial bool HasBookLists { get; set; }

    //首次加载时从数据库构建共享集合，后续调用不重复加载。
    public async Task LoadAsync()
    {
        await _loadGate.WaitAsync();
        try
        {
            if (_hasLoaded)
            {
                return;
            }

            IsLoading = true;
            await ReloadCollectionsAsync();
            _hasLoaded = true;
        }
        finally
        {
            //确认加载完成后始终释放互斥锁并复位加载状态。
            IsLoading = false;
            _loadGate.Release();
        }
    }

    //扫描用户选取的目录；要求先保存目录授权令牌。
    public async Task<IReadOnlyList<BookScanResult>> ScanBookListAsync(
        StorageFolder folder,
        string futureAccessToken)
    {
        if (string.IsNullOrWhiteSpace(futureAccessToken))
        {
            throw new InvalidOperationException(GetString("BooksViewModel_Error_SaveFolderAccess"));
        }

        var scanResults = await _bookScanner.ScanAsync(folder, futureAccessToken);
        //空结果视为未导入书籍，以本地化错误提示引导用户。
        if (scanResults.Count == 0)
        {
            throw new InvalidOperationException(string.Format(
                GetString("BooksViewModel_Error_NoBooksFound"),
                Environment.NewLine,
                folder.Path));
        }

        return scanResults;
    }

    //以数据库为事实来源导入书单，完成后刷新共享集合并排队生成封面。
    public async Task<BookList> ImportBookListAsync(
        StorageFolder folder,
        string futureAccessToken,
        IReadOnlyList<BookScanResult> scanResults)
    {
        //扫描结果或授权信息无效时不创建空书单。
        if (string.IsNullOrWhiteSpace(futureAccessToken))
        {
            throw new InvalidOperationException(GetString("BooksViewModel_Error_SaveFolderAccess"));
        }

        if (scanResults.Count == 0)
        {
            throw new InvalidOperationException(string.Format(
                GetString("BooksViewModel_Error_NoBooksFound"),
                Environment.NewLine,
                folder.Path));
        }

        await _loadGate.WaitAsync();
        IsLoading = true;
        try
        {
            //数据库操作串行完成后再替换/同步内存集合。
            var bookList = await DataAccess.AddOrGetBookListAsync(folder.Path, folder.Name, futureAccessToken);
            await UpdateBookListAccessTokenAsync(bookList, futureAccessToken);
            await AddScannedBooksToListAsync(bookList, scanResults);
            await ReloadCollectionsAsync();
            _hasLoaded = true;
            //封面不阻塞导入界面，稍后在后台逐项生成。
            QueueCoverGeneration(scanResults);
            return bookList;
        }
        finally
        {
            IsLoading = false;
            _loadGate.Release();
        }
    }

    //重新扫描所有已保存授权的目录并同步数据库关联。
    public async Task RefreshBookListsAsync()
    {
        await _loadGate.WaitAsync();
        IsLoading = true;
        try
        {
            //暂存扫描结果，等书库集合更新完成后统一生成封面。
            var pendingCoverResults = new List<BookScanResult>();
            foreach (var bookList in BookLists.ToArray())
            {
                //失效或缺失授权的目录跳过，保留其现有书单数据。
                var folder = await _folderAccessService.TryGetFolderAsync(bookList.FutureAccessToken);
                if (folder is null || string.IsNullOrWhiteSpace(bookList.FutureAccessToken))
                {
                    continue;
                }

                var scanResults = await _bookScanner.ScanAsync(folder, bookList.FutureAccessToken);
                var scannedBookIds = await AddScannedBooksToListAsync(bookList, scanResults);
                await DataAccess.SynchronizeBookListItemsAsync(bookList.Id, scannedBookIds);
                pendingCoverResults.AddRange(scanResults);
            }

            await ReloadCollectionsAsync();
            QueueCoverGeneration(pendingCoverResults);
        }
        finally
        {
            IsLoading = false;
            _loadGate.Release();
        }
    }

    //只为本次扫描仍存在的书籍启动后台封面任务。
    private void QueueCoverGeneration(IReadOnlyList<BookScanResult> scanResults)
    {
        foreach (var scanResult in scanResults)
        {
            var book = Books.FirstOrDefault(candidate =>
                string.Equals(candidate.BookPath, GetStorageKey(scanResult), StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ArchiveEntryPath, scanResult.ArchiveEntryPath, StringComparison.OrdinalIgnoreCase));
            if (book is not null)
            {
                _ = GenerateCoverInBackgroundAsync(book, scanResult);
            }
        }
    }

    //生成并持久化封面；失败时保留无封面状态，不影响导入结果。
    private async Task GenerateCoverInBackgroundAsync(Book book, BookScanResult scanResult)
    {
        try
        {
            var coverPath = await GenerateCoverAsync(scanResult);
            if (coverPath is null)
            {
                return;
            }

            //先写库再更新共享模型，确保封面路径重启后仍可恢复。
            await DataAccess.UpdateBookCoverPathAsync(book.Id, coverPath);
            book.CoverPath = coverPath;
        }
        catch
        {
            //后台封面失败不应打断阅读或其他扫描任务。
        }
    }

    //按书籍格式选择封面来源，并通过门闩限制同时解码数量。
    private async Task<string?> GenerateCoverAsync(BookScanResult scanResult)
    {
        await _coverGenerationGate.WaitAsync();
        try
        {
            //目录图片书从授权目录定位图片；归档图片书走文件路径。
            if (scanResult.Format == BookFormat.ImageCollection
                && scanResult.ArchiveImageEntryPaths.Count == 0)
            {
                var folder = await TryGetFolderAsync(
                    scanResult.SourceAccessToken,
                    scanResult.RelativePath);
                return folder is null
                    ? null
                    : await _bookCoverService.CreateImageFolderCoverAsync(folder);
            }

            var file = await _folderAccessService.TryGetFileAsync(
                scanResult.SourceAccessToken,
                scanResult.RelativePath);
            //授权失效或源文件已移动时返回无封面。
            if (file is null)
            {
                return null;
            }

            return scanResult.Format switch
            {
                BookFormat.Pdf => await _bookCoverService.CreatePdfCoverAsync(file),
                BookFormat.Epub => await _bookCoverService.CreateEpubCoverAsync(file),
                BookFormat.ImageCollection => await _bookCoverService.CreateZipCoverAsync(file),
                _ => null
            };
        }
        finally
        {
            _coverGenerationGate.Release();
        }
    }

    //从授权根目录逐段解析图片书所在子目录。
    private async Task<StorageFolder?> TryGetFolderAsync(
        string? folderToken,
        string relativePath)
    {
        var folder = await _folderAccessService.TryGetFolderAsync(folderToken);
        //目录令牌无效时不尝试解析相对路径。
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

    //使用存储键区分压缩包本体与压缩包内的书籍条目。
    private static string GetStorageKey(BookScanResult scanResult)
    {
        return string.IsNullOrWhiteSpace(scanResult.ArchiveEntryPath)
            ? scanResult.BookPath
            : $"{scanResult.BookPath}|{scanResult.ArchiveEntryPath}";
    }

    //重命名先持久化，再通知共享模型，避免 UI 显示未保存值。
    public async Task RenameBookListAsync(BookList bookList, string listName)
    {
        var normalizedName = listName.Trim();
        //空名称不允许写入数据库。
        if (normalizedName.Length == 0)
        {
            throw new ArgumentException(GetString("BooksViewModel_Error_EmptyBookListName"), nameof(listName));
        }

        await DataAccess.UpdateBookListNameAsync(bookList.Id, normalizedName);
        bookList.ListName = normalizedName;
    }

    //显示状态需数据库更新成功后再改变绑定属性。
    public async Task SetBookListVisibilityAsync(BookList bookList, bool isVisibility)
    {
        await DataAccess.UpdateBookListVisibilityAsync(bookList.Id, isVisibility);
        bookList.IsVisibility = isVisibility;
    }

    //全选操作先批量落库，再同步每个共享书单模型。
    public async Task SetAllBookListsVisibilityAsync(bool isVisibility)
    {
        await DataAccess.UpdateAllBookListsVisibilityAsync(isVisibility);
        foreach (var bookList in BookLists)
        {
            bookList.IsVisibility = isVisibility;
        }
    }

    //删除书单时串行删除数据库记录、更新引用关系并清理孤立封面缓存。
    public async Task DeleteBookListAsync(BookList bookList)
    {
        await _loadGate.WaitAsync();
        IsLoading = true;
        try
        {
            //先提交数据库删除，再更新应用级集合。
            await DataAccess.DeleteBookListAsync(bookList.Id);
            string?[] deletedCoverPaths;
            IsUpdatingCollections = true;
            try
            {
                BookLists.Remove(bookList);

                var remainingBookIds = BookLists
                    .SelectMany(bookListItem => bookListItem.Books)
                    .Select(book => book.Id)
                    .ToHashSet();
                //封面仍被其他书单引用时保留共享缓存文件。
                var remainingCoverPaths = Books
                    .Where(book => remainingBookIds.Contains(book.Id))
                    .Select(book => book.CoverPath)
                    .Where(coverPath => !string.IsNullOrWhiteSpace(coverPath))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                //只收集失去所有书单归属且不与其他记录共享的缓存路径。
                deletedCoverPaths = Books
                    .Where(book => !remainingBookIds.Contains(book.Id))
                    .Select(book => book.CoverPath)
                    .Where(coverPath => !string.IsNullOrWhiteSpace(coverPath)
                        && !remainingCoverPaths.Contains(coverPath))
                    .ToArray();

                for (var index = Books.Count - 1; index >= 0; index--)
                {
                    if (!remainingBookIds.Contains(Books[index].Id))
                    {
                        Books.RemoveAt(index);
                    }
                }

                HasBooks = Books.Count > 0;
                HasBookLists = BookLists.Count > 0;
            }
            finally
            {
                IsUpdatingCollections = false;
            }

            //通知页面更新空状态，再清理已经无引用的封面缓存。
            CollectionsUpdated?.Invoke(this, EventArgs.Empty);
            _bookCoverService.DeleteCoverCacheFiles(deletedCoverPaths);
        }
        finally
        {
            IsLoading = false;
            _loadGate.Release();
        }
    }

    //收藏状态以数据库写入成功为前提，再触发属性通知和投影刷新。
    public async Task SetFavoriteAsync(Book book, bool isFavorite)
    {
        await DataAccess.UpdateFavoriteAsync(book.Id, isFavorite);
        book.IsFavorite = isFavorite;
    }

    //读取本地化错误文案。
    private string GetString(string resourceKey)
    {
        return _resourceLoader.GetString(resourceKey);
    }

    //将扫描结果逐条写入书籍表并建立书单关联，返回本次书籍 ID 集合。
    private async Task<HashSet<int>> AddScannedBooksToListAsync(
        BookList bookList,
        IReadOnlyList<BookScanResult> scanResults)
    {
        var bookIds = new HashSet<int>();
        foreach (var scanResult in scanResults)
        {
            //归档图片路径列表序列化后存入书籍业务数据。
            var book = await DataAccess.AddOrGetBookAsync(
                scanResult.Title,
                scanResult.BookPath,
                scanResult.Format,
                scanResult.CoverPath,
                scanResult.RelativePath,
                scanResult.SourceAccessToken,
                scanResult.CoverRelativePath,
                scanResult.ArchiveEntryPath,
                scanResult.ArchiveImageEntryPaths.Count == 0
                    ? null
                    : JsonSerializer.Serialize(scanResult.ArchiveImageEntryPaths));
            await DataAccess.AddBookToListAsync(bookList.Id, book.Id);
            bookIds.Add(book.Id);
        }

        return bookIds;
    }

    //只有授权令牌变化时才访问数据库更新书单记录。
    private async Task UpdateBookListAccessTokenAsync(BookList bookList, string futureAccessToken)
    {
        if (!string.Equals(bookList.FutureAccessToken, futureAccessToken, StringComparison.Ordinal))
        {
            await DataAccess.UpdateBookListFutureAccessTokenAsync(bookList.Id, futureAccessToken);
            bookList.FutureAccessToken = futureAccessToken;
        }
    }

    //重新读取数据库快照，并尽量复用现有模型实例以保留页面绑定。
    private async Task ReloadCollectionsAsync()
    {
        var books = await DataAccess.GetBooksAsync();
        var bookLists = await DataAccess.GetBookListsAsync();

        //批量变更期间屏蔽页面对中间集合状态的重复响应。
        IsUpdatingCollections = true;
        try
        {
            var mergedBooks = books.Select(MergeBook).ToArray();
            var booksById = mergedBooks.ToDictionary(book => book.Id);
            SynchronizeCollection(Books, mergedBooks, book => book.Id);

            var mergedBookLists = bookLists.Select(bookList => MergeBookList(bookList, booksById)).ToArray();
            SynchronizeCollection(BookLists, mergedBookLists, bookList => bookList.Id);

            HasBooks = Books.Count > 0;
            HasBookLists = BookLists.Count > 0;
        }
        finally
        {
            IsUpdatingCollections = false;
        }

        //只在两个集合都完成同步后广播一次完成事件。
        CollectionsUpdated?.Invoke(this, EventArgs.Empty);
    }

    //以数据库快照刷新现有书籍对象，避免替换后断开界面引用。
    private Book MergeBook(Book source)
    {
        var existing = Books.FirstOrDefault(book => book.Id == source.Id);
        if (existing is null)
        {
            return source;
        }

        //复用实例并同步所有持久化字段及可观察状态。
        existing.Title = source.Title;
        existing.CoverPath = source.CoverPath;
        existing.ReadingProgress = source.ReadingProgress;
        existing.DateAdded = source.DateAdded;
        existing.DateLastOpened = source.DateLastOpened;
        existing.BookPath = source.BookPath;
        existing.RelativePath = source.RelativePath;
        existing.ArchiveEntryPath = source.ArchiveEntryPath;
        existing.SourceAccessToken = source.SourceAccessToken;
        existing.CoverRelativePath = source.CoverRelativePath;
        existing.ArchiveImageEntryPathsJson = source.ArchiveImageEntryPathsJson;
        existing.Format = source.Format;
        existing.IsFavorite = source.IsFavorite;
        return existing;
    }

    //保留现有书单实例和书籍集合，同时更新其数据库属性。
    private BookList MergeBookList(BookList source, IReadOnlyDictionary<int, Book> booksById)
    {
        var existing = BookLists.FirstOrDefault(bookList => bookList.Id == source.Id);
        var merged = existing ?? source;
        merged.ListName = source.ListName;
        merged.BookListPath = source.BookListPath;
        merged.FutureAccessToken = source.FutureAccessToken;
        //显示状态必须从数据库快照同步，保证跨页面状态一致。
        merged.IsVisibility = source.IsVisibility;

        var mergedBooks = source.Books
            .Where(book => booksById.ContainsKey(book.Id))
            .Select(book => booksById[book.Id])
            .ToArray();
        SynchronizeCollection(merged.Books, mergedBooks, book => book.Id);
        return merged;
    }

    //按稳定 ID 对比集合，只发出必要的替换、插入、移动和移除通知。
    private static void SynchronizeCollection<T>(
        ObservableCollection<T> collection,
        IReadOnlyList<T> desiredItems,
        Func<T, int> getId)
        where T : class
    {
        for (var desiredIndex = 0; desiredIndex < desiredItems.Count; desiredIndex++)
        {
            var desiredItem = desiredItems[desiredIndex];
            var desiredId = getId(desiredItem);
            //目标索引已有正确项目时避免发出多余集合通知。
            if (desiredIndex < collection.Count && getId(collection[desiredIndex]) == desiredId)
            {
                if (!ReferenceEquals(collection[desiredIndex], desiredItem))
                {
                    collection[desiredIndex] = desiredItem;
                }

                continue;
            }

            //先寻找后续位置的现有项目，减少完整清空重建带来的 UI 闪烁。
            var existingIndex = -1;
            for (var index = desiredIndex + 1; index < collection.Count; index++)
            {
                if (getId(collection[index]) == desiredId)
                {
                    existingIndex = index;
                    break;
                }
            }

            //新增项目、移动同一实例或替换不同实例分别使用最小集合操作。
            if (existingIndex < 0)
            {
                collection.Insert(desiredIndex, desiredItem);
            }
            else if (ReferenceEquals(collection[existingIndex], desiredItem))
            {
                collection.Move(existingIndex, desiredIndex);
            }
            else
            {
                collection.RemoveAt(existingIndex);
                collection.Insert(desiredIndex, desiredItem);
            }
        }

        //移除目标快照之外的尾部项目，完成最终集合对齐。
        while (collection.Count > desiredItems.Count)
        {
            collection.RemoveAt(collection.Count - 1);
        }
    }

}