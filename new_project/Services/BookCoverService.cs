using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace new_project.Services;

public sealed class BookCoverService
{
    //所有生成封面统一裁切到卡片使用的纵向尺寸。
    private const uint CoverWidth = 480;
    private const uint CoverHeight = 678;
    private const string CoverFolderName = "Covers";

    //封面缓存仅保存 PNG，源图片扩展名用于选择可解码的输入文件。
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp"
    };

    //所有生成缓存集中放在应用本地数据目录，不写入书籍源目录。
    public static string CacheFolderPath => Path.Combine(
        ApplicationData.Current.LocalFolder.Path,
        CoverFolderName);

    //清除缓存目录内的 PNG；不递归触碰其他数据文件。
    public async Task ClearCoverCacheAsync()
    {
        if (!Directory.Exists(CacheFolderPath))
        {
            return;
        }

        //仅枚举缓存目录顶层封面文件，保持清理范围明确。
        foreach (var filePath in Directory.EnumerateFiles(CacheFolderPath, "*.png", SearchOption.TopDirectoryOnly))
        {
            File.Delete(filePath);
        }

        await Task.CompletedTask;
    }

    //删除指定书籍已失效的缓存，同时限制路径必须位于应用封面目录内。
    public void DeleteCoverCacheFiles(IEnumerable<string?> coverPaths)
    {
        //标准化目录路径并补齐分隔符，避免前缀相似的外部路径被误删。
        var cacheFolderPath = Path.GetFullPath(CacheFolderPath);
        var cacheFolderPrefix = Path.EndsInDirectorySeparator(cacheFolderPath)
            ? cacheFolderPath
            : cacheFolderPath + Path.DirectorySeparatorChar;

        foreach (var coverPath in coverPaths)
        {
            //空缓存路径无需处理。
            if (string.IsNullOrWhiteSpace(coverPath))
            {
                continue;
            }

            //无效路径格式无法安全校验，因此跳过该路径。
            string fullCoverPath;
            try
            {
                fullCoverPath = Path.GetFullPath(coverPath);
            }
            catch (Exception exception) when (exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
            {
                continue;
            }

            //只清理目录内 PNG，数据库中的外部封面引用不会被删除。
            if (!fullCoverPath.StartsWith(cacheFolderPrefix, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(fullCoverPath), ".png", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            //缓存被占用或权限受限时保留文件，不影响书单删除流程。
            try
            {
                File.Delete(fullCoverPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    //从图片文件夹选取名称排序后的第一张支持图片作为封面。
    public async Task<string?> CreateImageFolderCoverAsync(StorageFolder folder)
    {
        try
        {
            var imageFile = (await folder.GetFilesAsync())
                .Where(file => ImageExtensions.Contains(file.FileType))
                .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            return imageFile is null
                ? null
                : await CreateImageCoverAsync(imageFile);
        }
        catch
        {
            //源目录不可读或图片解码失败时允许书籍继续导入但不显示封面。
            return null;
        }
    }

    //从 EPUB 包清单解析优先封面，并将归档图片写入应用缓存。
    public async Task<string?> CreateEpubCoverAsync(StorageFile file)
    {
        try
        {
            await using var epubStream = await file.OpenStreamForReadAsync();
            using var archive = new ZipArchive(epubStream, ZipArchiveMode.Read);
            //EPUB 容器元数据用于找到 OPF 包文档及其资源清单。
            var containerEntry = FindArchiveEntry(archive, "META-INF/container.xml");
            if (containerEntry is null)
            {
                return null;
            }

            using var containerStream = containerEntry.Open();
            var container = await XDocument.LoadAsync(containerStream, LoadOptions.None, default);
            var opfPath = container.Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "rootfile")?
                .Attribute("full-path")?.Value;
            opfPath = NormalizeArchivePath(opfPath);
            if (opfPath is null)
            {
                return null;
            }

            var packageEntry = FindArchiveEntry(archive, opfPath);
            if (packageEntry is null)
            {
                return null;
            }

            using var packageStream = packageEntry.Open();
            var package = await XDocument.LoadAsync(packageStream, LoadOptions.None, default);
            var manifest = package.Descendants()
                .Where(element => element.Name.LocalName == "item")
                .Select(element => new EpubManifestItem(
                    element.Attribute("id")?.Value ?? string.Empty,
                    ResolveArchivePath(opfPath, element.Attribute("href")?.Value),
                    element.Attribute("media-type")?.Value ?? string.Empty,
                    element.Attribute("properties")?.Value ?? string.Empty))
                .Where(item => item.Path is not null)
                .ToArray();

            //优先使用标准 cover-image 属性，兼容旧版 meta cover 引用。
            var coverItem = manifest.FirstOrDefault(item =>
                item.Properties.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Contains("cover-image", StringComparer.OrdinalIgnoreCase));
            if (coverItem is null)
            {
                var coverId = package.Descendants()
                    .Where(element => element.Name.LocalName == "meta")
                    .Where(element => string.Equals(
                        element.Attribute("name")?.Value,
                        "cover",
                        StringComparison.OrdinalIgnoreCase))
                    .Select(element => element.Attribute("content")?.Value)
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
                coverItem = manifest.FirstOrDefault(item =>
                    string.Equals(item.Id, coverId, StringComparison.Ordinal));
            }

            //没有有效封面声明时，从支持的清单图片中稳定选取一个回退项。
            var imageItem = coverItem is not null && IsSupportedImage(coverItem)
                ? coverItem
                : manifest
                    .Where(IsSupportedImage)
                    .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            if (imageItem?.Path is null)
            {
            //畸形或不完整 EPUB 不阻断书库加载。
                return null;
            }

            var imageEntry = FindArchiveEntry(archive, imageItem.Path);
            return imageEntry is null
                ? null
                : await CreateArchiveImageCoverAsync(file, imageEntry);
        }
        catch
        {
            return null;
        }
    }

    //将 PDF 首页渲染为缓存封面，已有缓存时避免重复解码。
    public async Task<string?> CreatePdfCoverAsync(StorageFile file)
    {
        try
        {
            var cacheFile = await GetCacheFileAsync(await GetCacheKeyAsync(file));
            if (cacheFile is not null)
            {
                return cacheFile.Path;
            }

            await using var sourceStream = await file.OpenStreamForReadAsync();
            using var randomAccessStream = sourceStream.AsRandomAccessStream();
            var document = await PdfDocument.LoadFromStreamAsync(randomAccessStream);
            if (document.PageCount == 0)
            {
            //损坏或不支持的 PDF 仅跳过封面生成。
                return null;
            }

            cacheFile = await CreateCacheFileAsync(await GetCacheKeyAsync(file));
            await RenderPdfPageAsync(document.GetPage(0), cacheFile);
            return cacheFile.Path;
        }
        catch
        {
            return null;
        }
    }

    //从 ZIP 根目录选取第一张图片；当前图片书阅读模型不展开嵌套目录。
    public async Task<string?> CreateZipCoverAsync(StorageFile archiveFile)
    {
        try
        {
            await using var archiveStream = await archiveFile.OpenStreamForReadAsync();
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
            if (archive.Entries.Any(entry => entry.FullName.Contains('/') || entry.FullName.Contains('\\')))
            {
                return null;
            }

            var imageEntry = archive.Entries
                .Where(entry => ImageExtensions.Contains(Path.GetExtension(entry.Name)))
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (imageEntry is null)
            {
                return null;
            }

            //已有缓存直接复用；没有缓存时解码条目并写入独立缓存文件。
            var cacheKey = await GetCacheKeyAsync(archiveFile, imageEntry.FullName);
            var cacheFile = await GetCacheFileAsync(cacheKey);
            if (cacheFile is not null)
            {
                return cacheFile.Path;
            }

            using var entryStream = imageEntry.Open();
            using var imageStream = new MemoryStream();
            await entryStream.CopyToAsync(imageStream);
            imageStream.Position = 0;
            cacheFile = await CreateCacheFileAsync(cacheKey);
            await CreateImageCoverAsync(imageStream.AsRandomAccessStream(), cacheFile);
            return cacheFile.Path;
        }
        catch
        {
            //读取或解码压缩包失败时返回无封面状态。
            return null;
        }
    }

    //对普通图片文件使用内容属性生成缓存键，并复用现有缓存。
    private async Task<string?> CreateImageCoverAsync(StorageFile file)
    {
        var cacheKey = await GetCacheKeyAsync(file);
        var cacheFile = await GetCacheFileAsync(cacheKey);
        if (cacheFile is not null)
        {
            return cacheFile.Path;
        }

        await using var sourceStream = await file.OpenStreamForReadAsync();
        using var randomAccessStream = sourceStream.AsRandomAccessStream();
        cacheFile = await CreateCacheFileAsync(cacheKey);
        await CreateImageCoverAsync(randomAccessStream, cacheFile);
        return cacheFile.Path;
    }

    //按固定纵横比等比放大后居中裁切，保持输出卡片尺寸一致。
    private static async Task CreateImageCoverAsync(
        IRandomAccessStream sourceStream,
        StorageFile outputFile)
    {
        var decoder = await BitmapDecoder.CreateAsync(sourceStream);
        //覆盖目标区域的最小缩放倍数，确保裁切后无空白边缘。
        var scale = Math.Max(
            (double)CoverWidth / decoder.PixelWidth,
            (double)CoverHeight / decoder.PixelHeight);
        var scaledWidth = (uint)Math.Ceiling(decoder.PixelWidth * scale);
        var scaledHeight = (uint)Math.Ceiling(decoder.PixelHeight * scale);
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledWidth,
            ScaledHeight = scaledHeight,
            InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds
            {
                X = (scaledWidth - CoverWidth) / 2,
                Y = (scaledHeight - CoverHeight) / 2,
                Width = CoverWidth,
                Height = CoverHeight
            }
        };

        //输出缓存统一编码为 PNG，便于 WinUI 图片控件读取。
        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        await SavePngAsync(bitmap, outputFile);
    }

    //从 EPUB 指定图片条目生成缓存，缓存键包含归档内路径。
    private static async Task<string?> CreateArchiveImageCoverAsync(
        StorageFile archiveFile,
        ZipArchiveEntry imageEntry)
    {
        //拒绝无法规范化的条目路径，避免生成不稳定缓存键。
        var entryPath = NormalizeArchivePath(imageEntry.FullName);
        if (entryPath is null)
        {
            return null;
        }

        var cacheKey = await GetCacheKeyAsync(archiveFile, entryPath);
        var cacheFile = await GetCacheFileAsync(cacheKey);
        if (cacheFile is not null)
        {
            return cacheFile.Path;
        }

        using var entryStream = imageEntry.Open();
        using var imageStream = new MemoryStream();
        await entryStream.CopyToAsync(imageStream);
        imageStream.Position = 0;
        cacheFile = await CreateCacheFileAsync(cacheKey);
        using var randomAccessStream = imageStream.AsRandomAccessStream();
        await CreateImageCoverAsync(randomAccessStream, cacheFile);
        return cacheFile.Path;
    }

    //按目标封面比例裁切 PDF 首页中间区域再渲染。
    private static async Task RenderPdfPageAsync(PdfPage page, StorageFile outputFile)
    {
        var pageSize = page.Size;
        var targetAspectRatio = (double)CoverWidth / CoverHeight;
        var pageAspectRatio = pageSize.Width / pageSize.Height;
        Rect sourceRect;
        //宽页面裁左右边，窄页面裁上下边以填充固定纵向画布。
        if (pageAspectRatio > targetAspectRatio)
        {
            var cropWidth = pageSize.Height * targetAspectRatio;
            sourceRect = new Rect((pageSize.Width - cropWidth) / 2, 0, cropWidth, pageSize.Height);
        }
        else
        {
            var cropHeight = pageSize.Width / targetAspectRatio;
            sourceRect = new Rect(0, (pageSize.Height - cropHeight) / 2, pageSize.Width, cropHeight);
        }

        using var outputStream = await outputFile.OpenAsync(FileAccessMode.ReadWrite);
        outputStream.Size = 0;
        var options = new PdfPageRenderOptions
        {
            BitmapEncoderId = BitmapEncoder.PngEncoderId,
            DestinationWidth = CoverWidth,
            DestinationHeight = CoverHeight,
            SourceRect = sourceRect,
            BackgroundColor = Color.FromArgb(255, 255, 255, 255),
            IsIgnoringHighContrast = true
        };
        await page.RenderToStreamAsync(outputStream, options);
        await outputStream.FlushAsync();
    }

    //把位图写入已经创建的 PNG 缓存文件。
    private static async Task SavePngAsync(SoftwareBitmap bitmap, StorageFile outputFile)
    {
        using var outputStream = await outputFile.OpenAsync(FileAccessMode.ReadWrite);
        outputStream.Size = 0;
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
        encoder.SetSoftwareBitmap(bitmap);
        encoder.IsThumbnailGenerated = false;
        await encoder.FlushAsync();
    }

    //确保缓存目录存在，并按缓存键创建或替换 PNG 文件。
    private static async Task<StorageFile> CreateCacheFileAsync(string cacheKey)
    {
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
            CoverFolderName,
            CreationCollisionOption.OpenIfExists);
        return await folder.CreateFileAsync(
            $"{cacheKey}.png",
            CreationCollisionOption.ReplaceExisting);
    }

    //获取缓存文件；文件不存在视作缓存未命中。
    private static async Task<StorageFile?> GetCacheFileAsync(string cacheKey)
    {
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
            CoverFolderName,
            CreationCollisionOption.OpenIfExists);
        try
        {
            return await folder.GetFileAsync($"{cacheKey}.png");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    //将源路径、大小、修改时间和归档条目组合后哈希，变化时生成新缓存。
    private static async Task<string> GetCacheKeyAsync(StorageFile file, string? entryPath = null)
    {
        var properties = await file.GetBasicPropertiesAsync();
        var value = string.Join(
            "|",
            "v2",
            file.Path,
            properties.Size,
            properties.DateModified.UtcDateTime.Ticks,
            entryPath ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    //按规范化后的路径查找 ZIP 条目，忽略路径大小写差异。
    private static ZipArchiveEntry? FindArchiveEntry(ZipArchive archive, string path)
    {
        var normalizedPath = NormalizeArchivePath(path);
        return normalizedPath is null
            ? null
            : archive.Entries.FirstOrDefault(entry =>
                string.Equals(
                    NormalizeArchivePath(entry.FullName),
                    normalizedPath,
                    StringComparison.OrdinalIgnoreCase));
    }

    //将 EPUB 相对资源路径基于 OPF 目录解析并规范化。
    private static string? ResolveArchivePath(string opfPath, string? href)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        var cleanHref = href.Split('#', 2)[0].Split('?', 2)[0];
        var opfDirectory = opfPath[..Math.Max(0, opfPath.LastIndexOf('/'))];
        return NormalizeArchivePath(string.IsNullOrEmpty(opfDirectory)
            ? cleanHref
            : $"{opfDirectory}/{cleanHref}");
    }

    //移除点路径并拒绝越过归档根目录的路径段。
    private static string? NormalizeArchivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var segments = Uri.UnescapeDataString(path)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        var normalizedSegments = new List<string>();
        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (normalizedSegments.Count == 0)
                {
                    return null;
                }

                normalizedSegments.RemoveAt(normalizedSegments.Count - 1);
                continue;
            }

            normalizedSegments.Add(segment);
        }

        return normalizedSegments.Count == 0
            ? null
            : string.Join('/', normalizedSegments);
    }

    //根据扩展名或媒体类型判断 EPUB 清单项是否为支持的图片。
    private static bool IsSupportedImage(EpubManifestItem item)
    {
        return item.Path is not null
            && (ImageExtensions.Contains(Path.GetExtension(item.Path))
                || item.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));
    }

    //保留 EPUB manifest 解析所需的最小字段集。
    private sealed record EpubManifestItem(
        string Id,
        string? Path,
        string MediaType,
        string Properties);
}
