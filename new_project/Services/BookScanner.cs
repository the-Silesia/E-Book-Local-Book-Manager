using new_project.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.Resources;
using Windows.Storage;

namespace new_project.Services;

public sealed class BookScanner
{
    //资源用于返回可本地化的压缩包路径校验错误。
    private static readonly ResourceLoader ResourceLoader = ResourceLoader.GetForViewIndependentUse();
    //目录扫描器只把这些图片扩展名识别为可阅读图片。
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp"
    };

    //当前支持识别为文档书籍的扩展名。
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt",
        ".pdf",
        ".epub"
    };

    //递归扫描用户选择的目录，并返回书籍元数据而不修改源文件。
    public async Task<IReadOnlyList<BookScanResult>> ScanAsync(
        StorageFolder folder,
        string sourceAccessToken)
    {
        var results = new List<BookScanResult>();
        await ScanDirectoryAsync(folder, results, sourceAccessToken, string.Empty, null);

        return results;
    }

    //先识别当前目录的文件，再扫描子目录；图片集合按目录聚合。
    private async Task ScanDirectoryAsync(
        StorageFolder directory,
        List<BookScanResult> results,
        string sourceAccessToken,
        string relativeDirectoryPath,
        string? titleOverride)
    {
        var files = (await directory.GetFilesAsync())
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var imageFiles = new List<StorageFile>();

        foreach (var file in files)
        {
            var extension = file.FileType;
            var relativePath = CombineRelativePath(relativeDirectoryPath, file.Name);

            if (ImageExtensions.Contains(extension))
            {
                //同一目录下的散图组成一个连续图片书。
                imageFiles.Add(file);
                continue;
            }

            if (DocumentExtensions.Contains(extension))
            {
                //优先读取文档元数据，缺少标题时回退到文件名。
                var fallbackTitle = Path.GetFileNameWithoutExtension(file.Name);
                var title = await BookMetadataReader.ReadTitleAsync(file, fallbackTitle);
                results.Add(new BookScanResult
                {
                    Format = GetDocumentFormat(extension),
                    Title = title,
                    BookPath = file.Path,
                    RelativePath = relativePath,
                    SourceAccessToken = sourceAccessToken
                });
                continue;
            }

            if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                //压缩包仅在满足支持的归档结构时作为书籍导入。
                await ScanArchiveAsync(file, results, sourceAccessToken, relativePath);
            }
        }

        if (imageFiles.Count > 0)
        {
            //记录图片源路径和相对路径，供阅读器与重新授权访问使用。
            var imageRelativePaths = imageFiles
                .Select(file => CombineRelativePath(relativeDirectoryPath, file.Name))
                .ToArray();
            var fallbackTitle = titleOverride ?? directory.Name;
            results.Add(new BookScanResult
            {
                Format = BookFormat.ImageCollection,
                Title = fallbackTitle,
                BookPath = directory.Path,
                RelativePath = relativeDirectoryPath,
                SourceAccessToken = sourceAccessToken,
                CoverRelativePath = imageRelativePaths[0],
                ImagePaths = imageFiles.Select(file => file.Path).ToArray(),
                ImageRelativePaths = imageRelativePaths
            });
        }

        //保持文件夹扫描顺序稳定，便于书库同步结果保持一致。
        var childDirectories = (await directory.GetFoldersAsync())
            .OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var childDirectory in childDirectories)
        {
            var childRelativeDirectoryPath = CombineRelativePath(relativeDirectoryPath, childDirectory.Name);
            await ScanDirectoryAsync(
                childDirectory,
                results,
                sourceAccessToken,
                childRelativeDirectoryPath,
                null);
        }
    }

    //识别根目录形式的图片压缩包；嵌套归档内容在其他路径校验中处理。
    private async Task ScanArchiveAsync(
        StorageFile archiveFile,
        List<BookScanResult> results,
        string sourceAccessToken,
        string archiveRelativePath)
    {
        var archiveEntries = await ReadArchiveEntriesAsync(archiveFile);
        //当前阅读器仅支持压缩包根目录直接包含图片的阅读形式。
        if (archiveEntries.Any(entry => entry.IsDirectory || entry.RelativePath.Contains('/')))
        {
            return;
        }

        var imageEntries = archiveEntries
            .Where(entry => !entry.IsDirectory && ImageExtensions.Contains(entry.Extension))
            .OrderBy(entry => entry.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        //没有可识别图片时不把普通 ZIP 误报为图片书。
        if (imageEntries.Length == 0)
        {
            return;
        }

        results.Add(new BookScanResult
        {
            Format = BookFormat.ImageCollection,
            Title = Path.GetFileNameWithoutExtension(archiveFile.Name),
            BookPath = archiveFile.Path,
            RelativePath = archiveRelativePath,
            SourceAccessToken = sourceAccessToken,
            ArchiveImageEntryPaths = imageEntries.Select(entry => entry.RelativePath).ToArray()
        });
    }

    //读取 ZIP 条目元数据并拒绝大小写不敏感的重复路径。
    private static async Task<IReadOnlyList<ArchiveEntryInfo>> ReadArchiveEntriesAsync(StorageFile archiveFile)
    {
        await using var inputStream = await archiveFile.OpenStreamForReadAsync();
        using var archive = new ZipArchive(inputStream, ZipArchiveMode.Read);
        var entries = new List<ArchiveEntryInfo>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        //归一化路径后再做重复检查，避免分隔符差异绕过校验。
        foreach (var entry in archive.Entries)
        {
            var segments = SplitArchivePath(entry.FullName);
            if (segments.Count == 0)
            {
                continue;
            }

            var normalizedPath = string.Join('/', segments);
            if (!paths.Add(normalizedPath))
            {
                throw new InvalidDataException(ResourceLoader.GetString("BookScanner_Error_DuplicateArchivePath"));
            }

            entries.Add(new ArchiveEntryInfo(
                normalizedPath,
                normalizedPath[..Math.Max(0, normalizedPath.LastIndexOf('/'))],
                Path.GetFileName(normalizedPath),
                Path.GetExtension(normalizedPath),
                entry.FullName.EndsWith("/", StringComparison.Ordinal)
                    || entry.FullName.EndsWith("\\", StringComparison.Ordinal)));
        }

        return entries;
    }

    //将归档文件按目录分组，为后续扫描结果构造提供统一视图。
    private static IReadOnlyList<ArchiveGroup> ClassifyArchiveEntries(
        IReadOnlyList<ArchiveEntryInfo> entries,
        string archiveName)
    {
        var groups = new Dictionary<string, ArchiveGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Where(entry => !entry.IsDirectory))
        {
            if (ImageExtensions.Contains(entry.Extension))
            {
                var group = GetOrCreateGroup(groups, entry.DirectoryPath, archiveName);
                group.Images.Add(entry);
                continue;
            }

            if (DocumentExtensions.Contains(entry.Extension))
            {
                var group = GetOrCreateGroup(groups, entry.DirectoryPath, archiveName);
                group.Documents.Add(entry);
            }
        }

        return groups.Values
            .Where(group => group.Images.Count > 0 || group.Documents.Count > 0)
            .OrderBy(group => group.RelativeDirectoryPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    //优先复用已创建分组；根目录组使用压缩包文件名作为标题。
    private static ArchiveGroup GetOrCreateGroup(
        Dictionary<string, ArchiveGroup> groups,
        string directoryPath,
        string archiveName)
    {
        if (groups.TryGetValue(directoryPath, out var group))
        {
            return group;
        }

        group = new ArchiveGroup(
            directoryPath,
            string.IsNullOrEmpty(directoryPath)
                ? Path.GetFileNameWithoutExtension(archiveName)
                : Path.GetFileName(directoryPath));
        groups.Add(directoryPath, group);
        return group;
    }

    //将归档内文档和图片分别转换为可持久化的扫描结果。
    private static void AddArchiveGroupResults(
        StorageFile archiveFile,
        string archiveRelativePath,
        string sourceAccessToken,
        ArchiveGroup group,
        List<BookScanResult> results)
    {
        foreach (var document in group.Documents.OrderBy(
            entry => entry.FileName,
            StringComparer.OrdinalIgnoreCase))
        {
            results.Add(new BookScanResult
            {
                Format = GetDocumentFormat(document.Extension),
                Title = Path.GetFileNameWithoutExtension(document.FileName),
                BookPath = archiveFile.Path,
                RelativePath = archiveRelativePath,
                ArchiveEntryPath = document.RelativePath,
                SourceAccessToken = sourceAccessToken
            });
        }

        if (group.Images.Count == 0)
        {
            return;
        }

        var imageEntryPaths = group.Images
            .OrderBy(entry => entry.FileName, StringComparer.OrdinalIgnoreCase)
            .Select(entry => entry.RelativePath)
            .ToArray();
        results.Add(new BookScanResult
        {
            Format = BookFormat.ImageCollection,
            Title = group.Title,
            BookPath = archiveFile.Path,
            RelativePath = archiveRelativePath,
            SourceAccessToken = sourceAccessToken,
            ArchiveEntryPath = group.RelativeDirectoryPath,
            ArchiveImageEntryPaths = imageEntryPaths
        });
    }

    //保留每个归档目录下的图片和文档清单。
    private sealed class ArchiveGroup(string relativeDirectoryPath, string title)
    {
        public string RelativeDirectoryPath { get; } = relativeDirectoryPath;
        public string Title { get; } = title;
        public List<ArchiveEntryInfo> Images { get; } = [];
        public List<ArchiveEntryInfo> Documents { get; } = [];
    }

    //保存规范化后的归档路径、文件名、扩展名和目录标记。
    private sealed record ArchiveEntryInfo(
        string RelativePath,
        string DirectoryPath,
        string FileName,
        string Extension,
        bool IsDirectory);

    //拒绝路径穿越和盘符语法，避免归档条目逃出压缩包命名空间。
    private static IReadOnlyList<string> SplitArchivePath(string entryPath)
    {
        var segments = entryPath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Contains(':'))
            {
                throw new InvalidDataException(ResourceLoader.GetString("BookScanner_Error_InvalidArchivePath"));
            }
        }

        return segments;
    }

    //使用统一的正斜杠格式记录授权目录内的相对位置。
    private static string CombineRelativePath(string directoryPath, string name)
    {
        return string.IsNullOrEmpty(directoryPath)
            ? name
            : $"{directoryPath}/{name}";
    }

    //根据文件扩展名映射阅读器格式，未支持格式保持 Unknown。
    private static BookFormat GetDocumentFormat(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            ".txt" => BookFormat.Text,
            ".pdf" => BookFormat.Pdf,
            ".epub" => BookFormat.Epub,
            _ => BookFormat.Unknown
        };
    }
}