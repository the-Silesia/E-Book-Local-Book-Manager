using new_project.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace new_project.Services;

public sealed class ReaderContentService : IDisposable
{
    private readonly FolderAccessService _folderAccessService = new();
    private readonly EpubContentService _epubContentService = new();
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();
    private IReadOnlyList<StorageFile> _imageFiles = [];
    private IReadOnlyList<string> _archiveImageEntryPaths = [];
    private PdfDocument? _pdfDocument;
    private IRandomAccessStream? _pdfStream;
    private Book? _currentBook;
    private bool _isArchiveImageCollection;

    public int PageCount => _pdfDocument is not null
        ? checked((int)_pdfDocument.PageCount)
        : _isArchiveImageCollection
            ? _archiveImageEntryPaths.Count
            : _imageFiles.Count;

    public bool IsPagedContent => _pdfDocument is not null || PageCount > 0;
    public ReaderContentKind ContentKind { get; private set; }
    public EpubContentService EpubContent => _epubContentService;

    public async Task LoadAsync(Book book)
    {
        Reset();
        _currentBook = book;

        if (book.Format == BookFormat.ImageCollection)
        {
            await LoadImageCollectionAsync(book);
            ContentKind = ReaderContentKind.Paged;
            return;
        }

        if (book.Format == BookFormat.Epub)
        {
            await _epubContentService.LoadAsync(book);
            ContentKind = ReaderContentKind.Epub;
            return;
        }

        if (book.Format == BookFormat.Pdf)
        {
            await LoadPdfAsync(book);
            ContentKind = ReaderContentKind.Paged;
            return;
        }

        if (book.Format != BookFormat.Text)
        {
            throw new NotSupportedException(GetString("ReaderPage_Error_UnsupportedFormat"));
        }

        ContentKind = ReaderContentKind.Text;
    }

    public async Task<byte[]> ReadPageAsync(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex));
        }

        if (_pdfDocument is not null)
        {
            using var stream = new InMemoryRandomAccessStream();
            using var page = _pdfDocument.GetPage((uint)pageIndex);
            await page.RenderToStreamAsync(stream);
            stream.Seek(0);
            return await ReadRandomAccessStreamAsync(stream);
        }

        if (_isArchiveImageCollection)
        {
            var file = await _folderAccessService.TryGetFileAsync(
                _currentBook?.SourceAccessToken,
                _currentBook?.RelativePath ?? string.Empty);
            if (file is null)
            {
                throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
            }

            await using var inputStream = await file.OpenStreamForReadAsync();
            using var archive = new ZipArchive(inputStream, ZipArchiveMode.Read);
            var expectedPath = NormalizeArchivePath(_archiveImageEntryPaths[pageIndex]);
            var entry = archive.Entries.FirstOrDefault(candidate =>
                string.Equals(NormalizeArchivePath(candidate.FullName), expectedPath, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                throw new FileNotFoundException(GetString("ReaderPage_Error_ImageNotFound"));
            }

            await using var entryStream = entry.Open();
            using var memoryStream = new MemoryStream();
            await entryStream.CopyToAsync(memoryStream);
            return memoryStream.ToArray();
        }

        await using var imageStream = await _imageFiles[pageIndex].OpenStreamForReadAsync();
        using var imageMemoryStream = new MemoryStream();
        await imageStream.CopyToAsync(imageMemoryStream);
        return imageMemoryStream.ToArray();
    }

    public void Dispose()
    {
        Reset();
        _epubContentService.Dispose();
    }

    private async Task LoadImageCollectionAsync(Book book)
    {
        if (!string.IsNullOrWhiteSpace(book.ArchiveImageEntryPathsJson))
        {
            _isArchiveImageCollection = true;
            _archiveImageEntryPaths = JsonSerializer.Deserialize<List<string>>(book.ArchiveImageEntryPathsJson) ?? [];
            if (_archiveImageEntryPaths.Count == 0)
            {
                throw new InvalidDataException(GetString("ReaderPage_Error_NoImages"));
            }

            return;
        }

        var folder = await TryGetFolderAsync(book.SourceAccessToken, book.RelativePath);
        if (folder is null)
        {
            throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
        }

        _imageFiles = (await folder.GetFilesAsync())
            .Where(file => IsImageFile(file.FileType))
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (_imageFiles.Count == 0)
        {
            throw new InvalidDataException(GetString("ReaderPage_Error_NoImages"));
        }
    }

    private async Task LoadPdfAsync(Book book)
    {
        var file = await _folderAccessService.TryGetFileAsync(book.SourceAccessToken, book.RelativePath);
        if (file is null)
        {
            throw new FileNotFoundException(GetString("ReaderPage_Error_RestoreBookFile"));
        }

        _pdfStream = await file.OpenAsync(FileAccessMode.Read);
        _pdfDocument = await PdfDocument.LoadFromStreamAsync(_pdfStream);
        if (_pdfDocument.PageCount == 0)
        {
            throw new InvalidDataException(GetString("ReaderPage_Error_NoPages"));
        }
    }

    private async Task<StorageFolder?> TryGetFolderAsync(string? folderToken, string relativePath)
    {
        var folder = await _folderAccessService.TryGetFolderAsync(folderToken);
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

    private void Reset()
    {
        _pdfDocument = null;
        _pdfStream?.Dispose();
        _pdfStream = null;
        _imageFiles = [];
        _archiveImageEntryPaths = [];
        _isArchiveImageCollection = false;
        _currentBook = null;
        ContentKind = ReaderContentKind.None;
        _epubContentService.Dispose();
    }

    private static async Task<byte[]> ReadRandomAccessStreamAsync(IRandomAccessStream stream)
    {
        var size = checked((uint)stream.Size);
        var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        reader.Dispose();
        return bytes;
    }

    private static bool IsImageFile(string fileType) => fileType is ".png" or ".jpg" or ".jpeg" or ".webp";

    private static string NormalizeArchivePath(string path) =>
        string.Join('/', path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));

    private string GetString(string resourceKey) => _resourceLoader.GetString(resourceKey);
}

public enum ReaderContentKind
{
    None,
    Text,
    Paged,
    Epub
}
