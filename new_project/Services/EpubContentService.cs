using new_project.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Windows.Storage;

namespace new_project.Services;

public sealed class EpubContentService : IDisposable
{
    private readonly FolderAccessService _folderAccessService = new();
    private Stream? _fileStream;
    private ZipArchive? _archive;
    private IReadOnlyList<EpubSpineItem> _spine = [];
    private string _packageDirectory = string.Empty;
    private EpubProgress? _pendingProgress;
    private bool _restoredProgressPending;

    public IReadOnlyList<EpubTocItem> TableOfContents { get; private set; } = [];
    public int ChapterCount => _spine.Count;

    public void SetInitialProgress(EpubProgress progress)
    {
        _pendingProgress = progress;
        _restoredProgressPending = true;
    }

    public string GetChapterUriForArchivePath(string path, string? fragment = null)
    {
        var archivePath = NormalizePath(path);
        var chapterIndex = archivePath is null ? -1 : IndexOfSpinePath(archivePath);
        if (chapterIndex < 0)
        {
            throw new InvalidDataException("EPUB link does not reference a spine chapter.");
        }

        return GetChapterUri(chapterIndex, fragment);
    }

    public async Task LoadAsync(Book book)
    {
        Dispose();
        var file = await _folderAccessService.TryGetFileAsync(book.SourceAccessToken, book.RelativePath);
        if (file is null)
        {
            throw new FileNotFoundException("EPUB source file could not be restored.");
        }

        _fileStream = await file.OpenStreamForReadAsync();
        _archive = new ZipArchive(_fileStream, ZipArchiveMode.Read, leaveOpen: true);
        var container = await LoadXmlAsync("META-INF/container.xml");
        var packagePath = NormalizePath(container.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "rootfile")?
            .Attribute("full-path")?.Value) ?? throw new InvalidDataException("EPUB package path is missing.");
        var packageDirectory = GetDirectory(packagePath);
        _packageDirectory = packageDirectory;
        var package = await LoadXmlAsync(packagePath);
        var manifest = package.Descendants()
            .Where(element => element.Name.LocalName == "item")
            .Select(element => new EpubManifestItem(
                element.Attribute("id")?.Value ?? string.Empty,
                ResolvePath(packageDirectory, element.Attribute("href")?.Value),
                element.Attribute("media-type")?.Value ?? string.Empty,
                element.Attribute("properties")?.Value ?? string.Empty))
            .Where(item => item.Path is not null)
            .ToDictionary(item => item.Id, StringComparer.Ordinal);

        _spine = package.Descendants()
            .Where(element => element.Name.LocalName == "itemref")
            .Select(element => manifest.GetValueOrDefault(element.Attribute("idref")?.Value ?? string.Empty))
            .Where(item => item is not null && IsDocument(item.MediaType))
            .Select(item => new EpubSpineItem(item!.Path!, item.MediaType))
            .ToArray();
        if (_spine.Count == 0)
        {
            throw new InvalidDataException("EPUB spine contains no readable chapters.");
        }

        var navItem = manifest.Values.FirstOrDefault(item =>
            item.Properties.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains("nav", StringComparer.OrdinalIgnoreCase));
        var ncxId = package.Descendants().FirstOrDefault(element => element.Name.LocalName == "spine")?
            .Attribute("toc")?.Value;
        var ncxItem = ncxId is null ? null : manifest.GetValueOrDefault(ncxId);
        try
        {
            TableOfContents = navItem is not null
                ? await LoadNavigationDocumentAsync(navItem.Path!)
                : ncxItem is not null
                    ? await LoadNcxAsync(ncxItem.Path!)
                    : [];
        }
        catch (Exception exception) when (exception is InvalidDataException or XmlException)
        {
            TableOfContents = [];
        }
    }

    public string GetChapterUri(int chapterIndex, string? fragment = null)
    {
        if (chapterIndex < 0 || chapterIndex >= _spine.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(chapterIndex));
        }

        var path = $"https://reader.epub/__reader__/chapter/{chapterIndex}";
        return string.IsNullOrEmpty(fragment) ? path : $"{path}#{Uri.EscapeDataString(fragment)}";
    }

    public string GetArchiveUri(string path) =>
        $"https://reader.epub/{string.Join('/', NormalizePath(path)?.Split('/')
            .Select(Uri.EscapeDataString) ?? [])}";

    public string GetArchiveUriRelativeToPackage(string path) =>
        GetArchiveUri(NormalizePath($"{_packageDirectory}/{path}") ?? string.Empty);

    public string GetArchiveUriRelativeToChapter(int chapterIndex, string path)
    {
        if (chapterIndex < 0 || chapterIndex >= _spine.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(chapterIndex));
        }

        var target = ResolvePath(GetDirectory(_spine[chapterIndex].Path), path);
        return target is null ? "about:blank" : GetArchiveUri(target);
    }

    public bool TryGetChapterLocation(string uri, out int chapterIndex, out string? fragment)
    {
        chapterIndex = -1;
        fragment = null;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var address)
            || !string.Equals(address.Host, "reader.epub", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = Uri.UnescapeDataString(address.AbsolutePath.TrimStart('/'));
        if (path.StartsWith("__reader__/chapter/", StringComparison.Ordinal)
            && int.TryParse(path["__reader__/chapter/".Length..], out chapterIndex)
            && chapterIndex >= 0 && chapterIndex < _spine.Count)
        {
            fragment = Uri.UnescapeDataString(address.Fragment.TrimStart('#'));
            return true;
        }

        var archivePath = NormalizePath(path);
        var index = archivePath is null ? -1 : IndexOfSpinePath(archivePath);
        if (index < 0)
        {
            return false;
        }

        chapterIndex = index;
        fragment = Uri.UnescapeDataString(address.Fragment.TrimStart('#'));
        return true;
    }

    public EpubResource? ReadResource(string uri)
    {
        if (_archive is null || !Uri.TryCreate(uri, UriKind.Absolute, out var address)
            || !string.Equals(address.Host, "reader.epub", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var requestPath = Uri.UnescapeDataString(address.AbsolutePath.TrimStart('/'));
        if (requestPath.StartsWith("__reader__/chapter/", StringComparison.Ordinal)
            && int.TryParse(requestPath["__reader__/chapter/".Length..], out var chapterIndex)
            && chapterIndex >= 0 && chapterIndex < _spine.Count)
        {
            return LoadChapterResource(chapterIndex);
        }

        var path = NormalizePath(requestPath);
        var spineChapterIndex = path is null ? -1 : IndexOfSpinePath(path);
        if (spineChapterIndex >= 0)
        {
            return LoadChapterResource(spineChapterIndex);
        }

        var resourceEntry = path is null ? null : FindEntry(path);
        if (resourceEntry is null)
        {
            return null;
        }

        using var resourceStream = resourceEntry.Open();
        using var memory = new MemoryStream();
        resourceStream.CopyTo(memory);
        return new EpubResource(GetMediaType(resourceEntry.FullName), memory.ToArray());
    }

    public void Dispose()
    {
        _archive?.Dispose();
        _archive = null;
        _fileStream?.Dispose();
        _fileStream = null;
        _spine = [];
        _packageDirectory = string.Empty;
        _pendingProgress = null;
        _restoredProgressPending = false;
        TableOfContents = [];
    }

    private async Task<XDocument> LoadXmlAsync(string path)
    {
        var entry = FindEntry(path) ?? throw new InvalidDataException($"EPUB entry not found: {path}");
        await using var stream = entry.Open();
        return await XDocument.LoadAsync(stream, LoadOptions.None, default);
    }

    private async Task<IReadOnlyList<EpubTocItem>> LoadNavigationDocumentAsync(string path)
    {
        var document = await LoadXmlAsync(path);
        var items = new List<EpubTocItem>();
        var navigationElements = document.Descendants()
            .Where(element => element.Name.LocalName == "nav")
            .ToArray();
        var nav = navigationElements.FirstOrDefault(element => element.Attributes()
            .Where(attribute => attribute.Name.LocalName == "type")
            .SelectMany(attribute => attribute.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Contains("toc", StringComparer.OrdinalIgnoreCase))
            ?? navigationElements.FirstOrDefault(element =>
                element.Elements().Any(child => child.Name.LocalName == "ol"));
        var list = nav?.Elements().FirstOrDefault(element => element.Name.LocalName == "ol");
        if (list is not null)
        {
            AddNavigationItems(list, 0, path, items);
        }

        return items;
    }

    private async Task<IReadOnlyList<EpubTocItem>> LoadNcxAsync(string path)
    {
        var document = await LoadXmlAsync(path);
        var items = new List<EpubTocItem>();
        var map = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "navMap");
        if (map is not null)
        {
            AddNcxItems(map, 0, path, items);
        }

        return items;
    }

    private void AddNavigationItems(XElement list, int depth, string documentPath, List<EpubTocItem> items)
    {
        foreach (var listItem in list.Elements().Where(element => element.Name.LocalName == "li"))
        {
            var link = listItem.Descendants().FirstOrDefault(element => element.Name.LocalName is "a" or "span");
            var href = link?.Attribute("href")?.Value;
            var label = link?.Value.Trim();
            AddTocItem(label, href, depth, documentPath, items);
            var nested = listItem.Elements().FirstOrDefault(element => element.Name.LocalName == "ol");
            if (nested is not null)
            {
                AddNavigationItems(nested, depth + 1, documentPath, items);
            }
        }
    }

    private void AddNcxItems(XElement parent, int depth, string documentPath, List<EpubTocItem> items)
    {
        foreach (var point in parent.Elements().Where(element => element.Name.LocalName == "navPoint"))
        {
            var label = point.Descendants().FirstOrDefault(element => element.Name.LocalName == "navLabel")?
                .Descendants().FirstOrDefault(element => element.Name.LocalName == "text")?.Value.Trim();
            var source = point.Descendants().FirstOrDefault(element => element.Name.LocalName == "content")?
                .Attribute("src")?.Value;
            AddTocItem(label, source, depth, documentPath, items);
            AddNcxItems(point, depth + 1, documentPath, items);
        }
    }

    private void AddTocItem(string? label, string? href, int depth, string documentPath, List<EpubTocItem> items)
    {
        if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(href))
        {
            return;
        }

        var parts = href.Split('#', 2);
        var target = ResolvePath(GetDirectory(documentPath), parts[0]);
        var chapter = target is null ? -1 : IndexOfSpinePath(target);
        if (chapter >= 0)
        {
            items.Add(new EpubTocItem(label, chapter, parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : null, depth));
        }
    }

    private string PrepareChapter(string markup, string chapterPath, int chapterIndex)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(markup, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            var escaped = System.Net.WebUtility.HtmlEncode(markup);
            return CreateFallbackDocument(escaped, chapterIndex);
        }

        foreach (var element in document.Descendants().Where(element =>
                     element.Name.LocalName.Equals("script", StringComparison.OrdinalIgnoreCase)
                     || element.Name.LocalName.Equals("iframe", StringComparison.OrdinalIgnoreCase)
                     || element.Name.LocalName.Equals("object", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            element.Remove();
        }

        foreach (var attribute in document.Descendants().Attributes().Where(attribute =>
                     attribute.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            attribute.Remove();
        }

        var head = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "head");
        if (head is null)
        {
            var html = document.Root?.Name.LocalName == "html" ? document.Root : null;
            head = new XElement(html?.Name.Namespace + "head");
            if (html is not null)
            {
                html.AddFirst(head);
            }
            else
            {
                document.AddFirst(new XElement("html", head, new XElement("body", document.Root)));
            }
        }

        var escapedChapterDirectory = string.Join('/', GetDirectory(chapterPath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));
        var baseUri = $"https://reader.epub/{escapedChapterDirectory}/";
        foreach (var attribute in document.Descendants().Attributes()
                     .Where(attribute => attribute.Name.LocalName is "href" or "src").ToArray())
        {
            var value = attribute.Value;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith('#')
                || value.StartsWith("//", StringComparison.Ordinal)
                || Uri.TryCreate(value, UriKind.Absolute, out _))
            {
                continue;
            }

            var parts = value.Split('#', 2);
            var targetPath = ResolvePath(GetDirectory(chapterPath), parts[0]);
            if (targetPath is null)
            {
                attribute.Remove();
                continue;
            }

            var targetChapterIndex = IndexOfSpinePath(targetPath);
            // 保持现有已校验的相对归档资源 URL 分支。
            attribute.Value = targetChapterIndex >= 0
                ? GetChapterUri(targetChapterIndex, parts.Length > 1 ? parts[1] : null)
                : GetArchiveUri(targetPath);
        }
        head.AddFirst(new XElement(head.Name.Namespace + "base", new XAttribute("href", baseUri)));
        head.AddFirst(new XElement(head.Name.Namespace + "meta",
            new XAttribute("http-equiv", "Content-Security-Policy"),
            new XAttribute("content", "default-src https://reader.epub data:; img-src https://reader.epub data:; style-src https://reader.epub 'unsafe-inline'; font-src https://reader.epub data:; script-src 'nonce-readerapp'; object-src 'none'; frame-src 'none'")));
        head.Add(new XElement(head.Name.Namespace + "script",
            new XAttribute("nonce", "readerapp"),
            new XAttribute("type", "text/javascript"),
            CreateProgressScript(chapterIndex)));
        head.Add(new XElement(head.Name.Namespace + "meta",
            new XAttribute("name", "reader-chapter"),
            new XAttribute("content", chapterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private string CreateFallbackDocument(string escapedMarkup, int chapterIndex) =>
        $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"reader-chapter\" content=\"{chapterIndex}\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'nonce-readerapp'\"></head><body><pre>{escapedMarkup}</pre><script nonce=\"readerapp\">{CreateProgressScript(chapterIndex)}</script></body></html>";

    private string CreateProgressScript(int chapterIndex)
    {
        var progress = _restoredProgressPending && _pendingProgress?.ChapterIndex == chapterIndex
            ? Math.Clamp(_pendingProgress.Fraction, 0, 1)
            : 0;
        var fraction = progress.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _restoredProgressPending = false;
        return $"(()=>{{let pending=false;const send=()=>{{if(pending)return;pending=true;requestAnimationFrame(()=>{{pending=false;const max=document.documentElement.scrollHeight-innerHeight;chrome.webview.postMessage({{chapter:{chapterIndex},fraction:max>0?scrollY/max:0,fragment:location.hash.slice(1)}})}})}};const restore=()=>{{if(location.hash){{const id=decodeURIComponent(location.hash.slice(1));document.getElementById(id)?.scrollIntoView()}}else scrollTo(0,Math.max(0,document.documentElement.scrollHeight-innerHeight)*{fraction});send()}};addEventListener('scroll',send,{{passive:true}});addEventListener('hashchange',send);addEventListener('load',restore);if(document.readyState==='complete')restore()}})();";
    }

    private ZipArchiveEntry? FindEntry(string path) => _archive?.Entries.FirstOrDefault(entry =>
        string.Equals(NormalizePath(entry.FullName), NormalizePath(path), StringComparison.OrdinalIgnoreCase));

    private EpubResource? LoadChapterResource(int chapterIndex)
    {
        var chapter = _spine[chapterIndex];
        var entry = FindEntry(chapter.Path);
        if (entry is null)
        {
            return null;
        }

        using var entryStream = entry.Open();
        using var reader = new StreamReader(entryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var markup = reader.ReadToEnd();
        return new EpubResource("application/xhtml+xml", Encoding.UTF8.GetBytes(
            PrepareChapter(markup, chapter.Path, chapterIndex)));
    }

    private int IndexOfSpinePath(string path) =>
        _spine.ToList().FindIndex(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));

    private static string? ResolvePath(string baseDirectory, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var path = relativePath.Split('#', 2)[0].Split('?', 2)[0];
        return NormalizePath(string.IsNullOrEmpty(baseDirectory) ? path : $"{baseDirectory}/{path}");
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = new List<string>();
        foreach (var segment in Uri.UnescapeDataString(path).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (normalized.Count == 0)
                {
                    return null;
                }

                normalized.RemoveAt(normalized.Count - 1);
                continue;
            }

            normalized.Add(segment);
        }

        return normalized.Count == 0 ? null : string.Join('/', normalized);
    }

    private static string GetDirectory(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? string.Empty : path[..separator];
    }

    private static bool IsDocument(string mediaType) =>
        mediaType is "application/xhtml+xml" or "text/html";

    private static string GetMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".css" => "text/css",
        ".xhtml" or ".html" or ".htm" => "application/xhtml+xml",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".webp" => "image/webp",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".ncx" => "application/x-dtbncx+xml",
        _ => "application/octet-stream"
    };
}

public sealed record EpubTocItem(string Title, int ChapterIndex, string? Fragment, int Depth)
{
    public string IndentedTitle => string.Concat(Enumerable.Repeat("　", Depth)) + Title;
}
public sealed record EpubResource(string ContentType, byte[] Content);
internal sealed record EpubSpineItem(string Path, string MediaType);
internal sealed record EpubManifestItem(string Id, string? Path, string MediaType, string Properties);
public sealed record EpubProgress(int ChapterIndex, double Fraction, string? Fragment);
