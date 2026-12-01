using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace new_project.Models.Repository;

public static class DataAccess
{
    //业务数据统一存入应用本地 SQLite 数据库。
    private const string DatabaseFileName = "books.db";
    //并发初始化时只允许一个调用创建表结构和执行迁移。
    private static readonly SemaphoreSlim InitializationLock = new(1, 1);
    private static bool _isInitialized;

    //数据库放在应用数据目录，不访问用户选取的源书籍文件夹。
    private static string DatabasePath => Path.Combine(
        ApplicationData.Current.LocalFolder.Path,
        DatabaseFileName);

    //建立数据库结构并为旧版本数据库补齐新增列。
    public static async Task InitializeAsync()
    {
        if (_isInitialized)
        {
            return;
        }

        //等待初始化锁后再次检查，避免并发调用重复执行 schema 变更。
        await InitializationLock.WaitAsync();
        try
        {
            if (_isInitialized)
            {
                return;
            }

            using var connection = CreateConnection();
            await connection.OpenAsync();

            //外键确保删除书单或书籍时关联记录按数据库约束清理。
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS Books (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    CoverPath TEXT NULL,
                    DateAdded TEXT NOT NULL,
                    BookPath TEXT NOT NULL UNIQUE,
                    RelativePath TEXT NOT NULL DEFAULT '',
                    ArchiveEntryPath TEXT NULL,
                    SourceAccessToken TEXT NULL,
                    CoverRelativePath TEXT NULL,
                    ArchiveImageEntryPathsJson TEXT NULL,
                     Format TEXT NOT NULL DEFAULT 'Text',
                    IsFavorite INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS ReadingProgress (
                    BookId INTEGER PRIMARY KEY,
                    Progress TEXT NOT NULL DEFAULT '0',
                    DateLastOpened TEXT NULL,
                    FOREIGN KEY (BookId) REFERENCES Books(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS BookLists (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ListName TEXT NOT NULL,
                    BookListPath TEXT NOT NULL UNIQUE,
                    FutureAccessToken TEXT NULL,
                    IsVisibility INTEGER NOT NULL DEFAULT 1
                );

                CREATE TABLE IF NOT EXISTS BookListItems (
                    BookListId INTEGER NOT NULL,
                    BookId INTEGER NOT NULL,
                    PRIMARY KEY (BookListId, BookId),
                    FOREIGN KEY (BookListId) REFERENCES BookLists(Id) ON DELETE CASCADE,
                    FOREIGN KEY (BookId) REFERENCES Books(Id) ON DELETE CASCADE
                );
                """;
            //先创建当前 schema，再对旧表执行逐列兼容迁移。
            await command.ExecuteNonQueryAsync();
            await AddFormatColumnIfNeededAsync(connection);
            await AddBookAccessColumnsIfNeededAsync(connection);
            await AddFutureAccessTokenColumnIfNeededAsync(connection);
            await AddBookListVisibilityColumnIfNeededAsync(connection);
            _isInitialized = true;
        }
        finally
        {
            InitializationLock.Release();
        }
    }

    //按最近阅读或添加时间顺序读取全部书籍及其阅读进度。
    public static async Task<IReadOnlyList<Book>> GetBooksAsync()
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        //LEFT JOIN 保留尚无阅读进度记录的书籍。
        command.CommandText = """
            SELECT
                b.Id,
                b.Title,
                b.CoverPath,
                b.DateAdded,
                b.BookPath,
                b.RelativePath,
                b.ArchiveEntryPath,
                b.SourceAccessToken,
                b.CoverRelativePath,
                b.ArchiveImageEntryPathsJson,
                b.Format,
                b.IsFavorite,
                p.Progress,
                p.DateLastOpened
            FROM Books AS b
            LEFT JOIN ReadingProgress AS p ON p.BookId = b.Id
            ORDER BY COALESCE(p.DateLastOpened, b.DateAdded) DESC;
            """;

        var books = new List<Book>();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            books.Add(ReadBook(reader));
        }

        return books;
    }

    //读取书单及其书籍关联，并还原首页可见状态。
    public static async Task<IReadOnlyList<BookList>> GetBookListsAsync()
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, ListName, BookListPath, FutureAccessToken, IsVisibility
            FROM BookLists
            ORDER BY ListName COLLATE NOCASE;
            """;

        var bookLists = new List<BookList>();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            bookLists.Add(new BookList(
                reader.GetString(reader.GetOrdinal("BookListPath")),
                reader.GetString(reader.GetOrdinal("ListName")))
            {
                Id = reader.GetInt32(reader.GetOrdinal("Id")),
                FutureAccessToken = ReadNullableString(reader, "FutureAccessToken"),
                IsVisibility = reader.GetInt32(reader.GetOrdinal("IsVisibility")) != 0
            });
        }

        //关联书籍单独读取，避免书单列与书籍列同名冲突。
        foreach (var bookList in bookLists)
        {
            var books = await GetBooksForListAsync(bookList.Id);
            foreach (var book in books)
            {
                bookList.Books.Add(book);
            }
        }

        return bookLists;
    }

    //兼容不带授权令牌的调用入口。
    public static Task<BookList> AddOrGetBookListAsync(string folderPath, string listName)
    {
        return AddOrGetBookListAsync(folderPath, listName, null);
    }

    //按规范化目录路径复用已有书单，否则插入默认可见的新书单。
    public static async Task<BookList> AddOrGetBookListAsync(
        string folderPath,
        string listName,
        string? futureAccessToken)
    {
        await InitializeAsync();

        var fullFolderPath = new DirectoryInfo(folderPath).FullName;
        using var connection = await OpenConnectionAsync();

        //同一源文件夹保持唯一书单，返回已有状态而不重置显示选项。
        using (var findCommand = connection.CreateCommand())
        {
            findCommand.CommandText = """
                SELECT Id, ListName, BookListPath, FutureAccessToken, IsVisibility
                FROM BookLists
                WHERE BookListPath = $bookListPath;
                """;
            findCommand.Parameters.AddWithValue("$bookListPath", fullFolderPath);

            using var reader = await findCommand.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return new BookList(
                    reader.GetString(reader.GetOrdinal("BookListPath")),
                    reader.GetString(reader.GetOrdinal("ListName")))
                {
                    Id = reader.GetInt32(reader.GetOrdinal("Id")),
                    FutureAccessToken = ReadNullableString(reader, "FutureAccessToken"),
                    IsVisibility = reader.GetInt32(reader.GetOrdinal("IsVisibility")) != 0
                };
            }
        }

        //新行由数据库 IsVisibility 默认值初始化为可见。
        using var insertCommand = connection.CreateCommand();
        insertCommand.CommandText = """
            INSERT INTO BookLists (ListName, BookListPath, FutureAccessToken)
            VALUES ($listName, $bookListPath, $futureAccessToken);
            SELECT last_insert_rowid();
            """;
        insertCommand.Parameters.AddWithValue("$listName", listName);
        insertCommand.Parameters.AddWithValue("$bookListPath", fullFolderPath);
        insertCommand.Parameters.AddWithValue("$futureAccessToken", (object?)futureAccessToken ?? DBNull.Value);
        var bookListId = Convert.ToInt32(await insertCommand.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

        return new BookList(fullFolderPath, listName)
        {
            Id = bookListId,
            FutureAccessToken = futureAccessToken
        };
    }

    //更新书单的 Windows 文件夹授权令牌。
    public static async Task UpdateBookListFutureAccessTokenAsync(int bookListId, string futureAccessToken)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BookLists SET FutureAccessToken = $futureAccessToken WHERE Id = $id;";
        command.Parameters.AddWithValue("$futureAccessToken", futureAccessToken);
        command.Parameters.AddWithValue("$id", bookListId);
        await command.ExecuteNonQueryAsync();
    }

    //批量切换所有书单的首页可见状态。
    public static async Task UpdateAllBookListsVisibilityAsync(bool isVisibility)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BookLists SET IsVisibility = $isVisibility;";
        command.Parameters.AddWithValue("$isVisibility", isVisibility ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    //持久化单个书单的首页可见状态。
    public static async Task UpdateBookListVisibilityAsync(int bookListId, bool isVisibility)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BookLists SET IsVisibility = $isVisibility WHERE Id = $id;";
        command.Parameters.AddWithValue("$isVisibility", isVisibility ? 1 : 0);
        command.Parameters.AddWithValue("$id", bookListId);
        await command.ExecuteNonQueryAsync();
    }

    //只更新书单显示名称，不触碰关联书籍或可见状态。
    public static async Task UpdateBookListNameAsync(int bookListId, string listName)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BookLists SET ListName = $listName WHERE Id = $id;";
        command.Parameters.AddWithValue("$listName", listName);
        command.Parameters.AddWithValue("$id", bookListId);
        await command.ExecuteNonQueryAsync();
    }

    //以事务同步书单与扫描结果的关联，并删除不再属于任何书单的书籍。
    public static async Task SynchronizeBookListItemsAsync(
        int bookListId,
        IReadOnlySet<int> scannedBookIds)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();

        //先收集现有关联，关闭 reader 后逐条删除已不在扫描结果中的项目。
        var existingBookIds = new List<int>();
        using (var findCommand = connection.CreateCommand())
        {
            findCommand.Transaction = transaction;
            findCommand.CommandText = "SELECT BookId FROM BookListItems WHERE BookListId = $bookListId;";
            findCommand.Parameters.AddWithValue("$bookListId", bookListId);
            using var reader = await findCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                existingBookIds.Add(reader.GetInt32(0));
            }
        }

        foreach (var existingBookId in existingBookIds)
        {
            if (scannedBookIds.Contains(existingBookId))
            {
                continue;
            }

            using var removeCommand = connection.CreateCommand();
            removeCommand.Transaction = transaction;
            removeCommand.CommandText = """
                DELETE FROM BookListItems
                WHERE BookListId = $bookListId AND BookId = $bookId;
                """;
            removeCommand.Parameters.AddWithValue("$bookListId", bookListId);
            removeCommand.Parameters.AddWithValue("$bookId", existingBookId);
            await removeCommand.ExecuteNonQueryAsync();
        }

        //清除失去所有书单关联的孤立书籍，外键会级联清理阅读进度。
        using (var cleanupCommand = connection.CreateCommand())
        {
            cleanupCommand.Transaction = transaction;
            cleanupCommand.CommandText = """
                DELETE FROM Books
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM BookListItems
                    WHERE BookListItems.BookId = Books.Id);
                """;
            await cleanupCommand.ExecuteNonQueryAsync();
        }

        //所有关联清理成功后一次提交，异常时由事务回滚。
        await transaction.CommitAsync();
    }

    //删除书单、关联项以及不再被其他书单引用的书籍。
    public static async Task DeleteBookListAsync(int bookListId)
    {
        await InitializeAsync();

        //事务保证书单及其关联清理保持原子性。
        using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();

        using (var removeItemsCommand = connection.CreateCommand())
        {
            removeItemsCommand.Transaction = transaction;
            removeItemsCommand.CommandText = "DELETE FROM BookListItems WHERE BookListId = $bookListId;";
            removeItemsCommand.Parameters.AddWithValue("$bookListId", bookListId);
            await removeItemsCommand.ExecuteNonQueryAsync();
        }

        using (var cleanupCommand = connection.CreateCommand())
        {
            cleanupCommand.Transaction = transaction;
            cleanupCommand.CommandText = """
                DELETE FROM Books
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM BookListItems
                    WHERE BookListItems.BookId = Books.Id);
                """;
            await cleanupCommand.ExecuteNonQueryAsync();
        }

        //最后删除书单记录，确保关联项先被显式清理。
        using (var removeListCommand = connection.CreateCommand())
        {
            removeListCommand.Transaction = transaction;
            removeListCommand.CommandText = "DELETE FROM BookLists WHERE Id = $bookListId;";
            removeListCommand.Parameters.AddWithValue("$bookListId", bookListId);
            await removeListCommand.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    //避免重复插入同一书单与书籍的关联。
    public static async Task AddBookToListAsync(int bookListId, int bookId)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO BookListItems (BookListId, BookId)
            VALUES ($bookListId, $bookId);
            """;
        command.Parameters.AddWithValue("$bookListId", bookListId);
        command.Parameters.AddWithValue("$bookId", bookId);
        await command.ExecuteNonQueryAsync();
    }

    //按数据库主键读取单本书籍及进度。
    public static async Task<Book?> GetBookAsync(int id)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                b.Id,
                b.Title,
                b.CoverPath,
                b.DateAdded,
                b.BookPath,
                b.RelativePath,
                b.ArchiveEntryPath,
                b.SourceAccessToken,
                b.CoverRelativePath,
                b.ArchiveImageEntryPathsJson,
                b.Format,
                b.IsFavorite,
                p.Progress,
                p.DateLastOpened
            FROM Books AS b
            LEFT JOIN ReadingProgress AS p ON p.BookId = b.Id
            WHERE b.Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

        using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBook(reader) : null;
    }

    //兼容旧调用方，将未提供的元数据使用默认格式转发处理。
    public static Task<Book> AddOrGetBookAsync(string title, string bookPath)
    {
        return AddOrGetBookAsync(title, bookPath, BookFormat.Text, null, null, null, null, null, null);
    }

    //封面生成在后台完成后单独回写其缓存路径。
    public static async Task UpdateBookCoverPathAsync(int bookId, string? coverPath)
    {
        await InitializeAsync();
        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Books SET CoverPath = $coverPath WHERE Id = $id;";
        command.Parameters.AddWithValue("$coverPath", (object?)coverPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", bookId);
        await command.ExecuteNonQueryAsync();
    }

    //根据源路径和归档条目查找书籍；存在则刷新元数据，否则事务性插入。
    public static async Task<Book> AddOrGetBookAsync(
        string title,
        string bookPath,
        BookFormat format,
        string? coverPath,
        string? relativePath,
        string? sourceAccessToken,
        string? coverRelativePath,
        string? archiveEntryPath,
        string? archiveImageEntryPathsJson)
    {
        await InitializeAsync();

        var fullPath = Path.GetFullPath(bookPath);
        //归档内不同书籍通过条目路径区分，共用外部压缩包文件。
        var storageKey = string.IsNullOrWhiteSpace(archiveEntryPath)
            ? fullPath
            : $"{fullPath}|{archiveEntryPath}";
        using var connection = await OpenConnectionAsync();

        //已存在时更新扫描元数据，但保留已有封面缓存以避免空值覆盖。
        using (var findCommand = connection.CreateCommand())
        {
            findCommand.CommandText = """
                SELECT Id
                FROM Books
                WHERE BookPath = $bookPath
                  AND COALESCE(ArchiveEntryPath, '') = COALESCE($archiveEntryPath, '');
                """;
            findCommand.Parameters.AddWithValue("$bookPath", storageKey);
            findCommand.Parameters.AddWithValue("$archiveEntryPath", (object?)archiveEntryPath ?? DBNull.Value);
            var existingId = await findCommand.ExecuteScalarAsync();
            if (existingId is not null && existingId != DBNull.Value)
            {
                using var updateCommand = connection.CreateCommand();
                updateCommand.CommandText = """
                    UPDATE Books SET
                        Title = $title,
                        CoverPath = COALESCE($coverPath, CoverPath),
                        RelativePath = $relativePath,
                        ArchiveEntryPath = $archiveEntryPath,
                        SourceAccessToken = $sourceAccessToken,
                        CoverRelativePath = $coverRelativePath,
                        ArchiveImageEntryPathsJson = $archiveImageEntryPathsJson,
                        Format = $format
                    WHERE Id = $id;
                    """;
                updateCommand.Parameters.AddWithValue("$title", title);
                updateCommand.Parameters.AddWithValue("$coverPath", (object?)coverPath ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("$relativePath", relativePath ?? string.Empty);
                updateCommand.Parameters.AddWithValue("$archiveEntryPath", (object?)archiveEntryPath ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("$sourceAccessToken", (object?)sourceAccessToken ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("$coverRelativePath", (object?)coverRelativePath ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("$archiveImageEntryPathsJson", (object?)archiveImageEntryPathsJson ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("$format", format.ToString());
                updateCommand.Parameters.AddWithValue("$id", existingId);
                await updateCommand.ExecuteNonQueryAsync();
                return (await GetBookAsync(Convert.ToInt32(existingId, CultureInfo.InvariantCulture)))!;
            }
        }

        //新书与初始阅读进度放在同一事务中写入。
        using var transaction = connection.BeginTransaction();
        using (var insertCommand = connection.CreateCommand())
        {
            insertCommand.Transaction = transaction;
            insertCommand.CommandText = """
                INSERT INTO Books (
                    Title,
                    DateAdded,
                    BookPath,
                    RelativePath,
                    ArchiveEntryPath,
                    SourceAccessToken,
                    CoverRelativePath,
                    ArchiveImageEntryPathsJson,
                    Format,
                    CoverPath)
                VALUES (
                    $title,
                    $dateAdded,
                    $bookPath,
                    $relativePath,
                    $archiveEntryPath,
                    $sourceAccessToken,
                    $coverRelativePath,
                    $archiveImageEntryPathsJson,
                    $format,
                    $coverPath);
                """;
            insertCommand.Parameters.AddWithValue("$title", title);
            insertCommand.Parameters.AddWithValue("$dateAdded", FormatDate(DateTimeOffset.UtcNow));
            insertCommand.Parameters.AddWithValue("$bookPath", storageKey);
            insertCommand.Parameters.AddWithValue("$relativePath", relativePath ?? string.Empty);
            insertCommand.Parameters.AddWithValue("$archiveEntryPath", (object?)archiveEntryPath ?? DBNull.Value);
            insertCommand.Parameters.AddWithValue("$sourceAccessToken", (object?)sourceAccessToken ?? DBNull.Value);
            insertCommand.Parameters.AddWithValue("$coverRelativePath", (object?)coverRelativePath ?? DBNull.Value);
            insertCommand.Parameters.AddWithValue("$archiveImageEntryPathsJson", (object?)archiveImageEntryPathsJson ?? DBNull.Value);
            insertCommand.Parameters.AddWithValue("$format", format.ToString());
            insertCommand.Parameters.AddWithValue("$coverPath", (object?)coverPath ?? DBNull.Value);
            await insertCommand.ExecuteNonQueryAsync();
        }

        long bookId;
        using (var idCommand = connection.CreateCommand())
        {
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid();";
            bookId = (long)(await idCommand.ExecuteScalarAsync())!;
        }

        //创建对应的初始进度记录，后续翻页时以 UPSERT 更新。
        using (var progressCommand = connection.CreateCommand())
        {
            progressCommand.Transaction = transaction;
            progressCommand.CommandText = """
                INSERT INTO ReadingProgress (BookId, Progress)
                VALUES ($bookId, '0');
                """;
            progressCommand.Parameters.AddWithValue("$bookId", bookId);
            await progressCommand.ExecuteNonQueryAsync();
        }

        //提交后重新读取完整记录，确保返回值与数据库映射一致。
        await transaction.CommitAsync();
        return (await GetBookAsync(Convert.ToInt32(bookId, CultureInfo.InvariantCulture)))!;
    }

    //保存阅读位置和最后打开时间，时间统一格式化为 UTC。
    public static async Task UpdateReadingProgressAsync(int bookId, string progress, DateTimeOffset lastOpened)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ReadingProgress (BookId, Progress, DateLastOpened)
            VALUES ($bookId, $progress, $lastOpened)
            ON CONFLICT(BookId) DO UPDATE SET
                Progress = excluded.Progress,
                DateLastOpened = excluded.DateLastOpened;
            """;
        command.Parameters.AddWithValue("$bookId", bookId);
        command.Parameters.AddWithValue("$progress", progress);
        command.Parameters.AddWithValue("$lastOpened", FormatDate(lastOpened));
        await command.ExecuteNonQueryAsync();
    }

    //读取指定书单的书籍，按标题排序用于管理页展示。
    private static async Task<IReadOnlyList<Book>> GetBooksForListAsync(int bookListId)
    {
        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                b.Id,
                b.Title,
                b.CoverPath,
                b.DateAdded,
                b.BookPath,
                b.RelativePath,
                b.ArchiveEntryPath,
                b.SourceAccessToken,
                b.CoverRelativePath,
                b.ArchiveImageEntryPathsJson,
                b.Format,
                b.IsFavorite,
                p.Progress,
                p.DateLastOpened
            FROM Books AS b
            INNER JOIN BookListItems AS i ON i.BookId = b.Id
            LEFT JOIN ReadingProgress AS p ON p.BookId = b.Id
            WHERE i.BookListId = $bookListId
            ORDER BY b.Title COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$bookListId", bookListId);

        var books = new List<Book>();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            books.Add(ReadBook(reader));
        }

        return books;
    }

    //更新收藏布尔值，SQLite 使用整数保存逻辑值。
    public static async Task UpdateFavoriteAsync(int bookId, bool isFavorite)
    {
        await InitializeAsync();

        using var connection = await OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Books SET IsFavorite = $isFavorite WHERE Id = $id;";
        command.Parameters.AddWithValue("$isFavorite", isFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$id", bookId);
        await command.ExecuteNonQueryAsync();
    }

    //为单次操作创建连接；调用方负责释放资源。
    private static SqliteConnection CreateConnection()
    {
        return new SqliteConnection($"Data Source={DatabasePath}");
    }

    //打开数据库连接并交由调用方法在作用域结束时释放。
    private static async Task<SqliteConnection> OpenConnectionAsync()
    {
        var connection = CreateConnection();
        await connection.OpenAsync();
        return connection;
    }

    //将查询列映射为可观察的领域模型。
    private static Book ReadBook(SqliteDataReader reader)
    {
        //日期、进度及可空字段统一在此处转换为模型类型。
        var book = new Book(
            reader.GetInt32(reader.GetOrdinal("Id")),
            reader.GetString(reader.GetOrdinal("Title")),
            reader.GetString(reader.GetOrdinal("BookPath")),
            ParseBookFormat(ReadNullableString(reader, "Format")),
            ReadNullableString(reader, "SourceAccessToken"),
            ReadNullableString(reader, "RelativePath") ?? "")
        {
            CoverPath = ReadNullableString(reader, "CoverPath"),
            ArchiveEntryPath = ReadNullableString(reader, "ArchiveEntryPath"),
            CoverRelativePath = ReadNullableString(reader, "CoverRelativePath"),
            ArchiveImageEntryPathsJson = ReadNullableString(reader, "ArchiveImageEntryPathsJson"),
            DateAdded = ParseDate(reader.GetString(reader.GetOrdinal("DateAdded"))),
            ReadingProgress = ReadNullableString(reader, "Progress") ?? "0",
            DateLastOpened = ReadNullableDate(reader, "DateLastOpened"),
            IsFavorite = reader.GetInt32(reader.GetOrdinal("IsFavorite")) != 0
        };

        return book;
    }

    //旧数据库升级时仅在 Format 列缺失的情况下添加默认格式。
    private static async Task AddFormatColumnIfNeededAsync(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(Books);";
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), "Format", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = "ALTER TABLE Books ADD COLUMN Format TEXT NOT NULL DEFAULT 'Text';";
        await alterCommand.ExecuteNonQueryAsync();
    }

    //为旧版 BookLists 增加默认可见列，存量书单迁移后默认显示。
    private static async Task AddBookListVisibilityColumnIfNeededAsync(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(BookLists);";
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), "IsVisibility", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = "ALTER TABLE BookLists ADD COLUMN IsVisibility INTEGER NOT NULL DEFAULT 1;";
        await alterCommand.ExecuteNonQueryAsync();
    }

    //根据当前表列清单补齐书籍路径及归档元数据字段。
    private static async Task AddBookAccessColumnsIfNeededAsync(SqliteConnection connection)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(Books);";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(1));
            }
        }

        var missingColumns = new[]
        {
            (Name: "RelativePath", Definition: "TEXT NOT NULL DEFAULT ''"),
            (Name: "ArchiveEntryPath", Definition: "TEXT NULL"),
            (Name: "SourceAccessToken", Definition: "TEXT NULL"),
            (Name: "CoverRelativePath", Definition: "TEXT NULL"),
            (Name: "ArchiveImageEntryPathsJson", Definition: "TEXT NULL")
        };
        foreach (var column in missingColumns)
        {
            if (columns.Contains(column.Name))
            {
                continue;
            }

            using var alterCommand = connection.CreateCommand();
            alterCommand.CommandText = $"ALTER TABLE Books ADD COLUMN {column.Name} {column.Definition};";
            await alterCommand.ExecuteNonQueryAsync();
        }
    }

    //旧版书单没有授权令牌时增加可空列，保留已有书单记录。
    private static async Task AddFutureAccessTokenColumnIfNeededAsync(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(BookLists);";
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), "FutureAccessToken", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = "ALTER TABLE BookLists ADD COLUMN FutureAccessToken TEXT NULL;";
        await alterCommand.ExecuteNonQueryAsync();
    }

    //数据库格式值无效或未知时映射为 Unknown。
    private static BookFormat ParseBookFormat(string? value)
    {
        return Enum.TryParse<BookFormat>(value, true, out var format)
            ? format
            : BookFormat.Unknown;
    }

    //将 SQL NULL 安全转换为 C# null。
    private static string? ReadNullableString(SqliteDataReader reader, string columnName)
    {
        var ordinal = reader.GetOrdinal(columnName);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    //可空日期先读取文本，再通过统一 UTC 解析逻辑转换。
    private static DateTimeOffset? ReadNullableDate(SqliteDataReader reader, string columnName)
    {
        var value = ReadNullableString(reader, columnName);
        return value is null ? null : ParseDate(value);
    }

    //使用 round-trip 格式保存 UTC 时间，保证偏移与精度信息可往返。
    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    //解析历史日期后统一转换为 UTC，供排序和阅读状态使用。
    private static DateTimeOffset ParseDate(string value)
    {
        return DateTimeOffset.Parse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal)
            .ToUniversalTime();
    }
}