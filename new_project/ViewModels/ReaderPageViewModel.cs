using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using new_project.Models.Repository;
using new_project.Models;
using new_project.Services;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using Windows.ApplicationModel.Resources;

namespace new_project.ViewModels;

public sealed partial class ReaderPageViewModel : ObservableObject
{
    private static readonly Regex ChapterHeadingPattern = new(
        @"^(?:第[〇零一二三四五六七八九十百千万\d]+[章节回卷集部篇](?:[：:、.．\s].*)?|(?:序章|楔子|前言|引言|序言|目录|尾声|后记|番外|附录)(?:[：:、.．\s].*)?|Chapter\s+[\dIVXLCDM]+(?:\s*[:：.\-]?\s*.*)?|(?:Prologue|Epilogue|Preface|Introduction|Afterword)(?:\s*[:：.\-]?\s*.*)?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly FolderAccessService _folderAccessService = new();
    private readonly ReaderContentService _contentService = new();
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForViewIndependentUse();
    private readonly SemaphoreSlim _progressSaveGate = new(1, 1);
    private Book? _currentBook;
    private string _textContent = string.Empty;
    private ReaderTextParagraph? _selectedHeading;
    private double _progress;
    private int _currentPageIndex;
    private bool _isPagedReader;
    private bool _isLoading;
    private ReaderContentKind _contentKind;
    private byte[]? _currentPageImage;
    private string _txtFontFamilyName = AppSettingsService.Current.TxtFontFamily;
    private double _txtFontSize = AppSettingsService.Current.TxtFontSize;
    private double _txtLineSpacing = AppSettingsService.Current.TxtLineSpacing;
    private EpubProgress _epubProgress = new(0, 0, null);
    private EpubTocItem? _selectedEpubTocItem;

    public string TextContent
    {
        get => _textContent;
        private set => SetProperty(ref _textContent, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public ReaderTextParagraph? SelectedHeading
    {
        get => _selectedHeading;
        set => SetProperty(ref _selectedHeading, value);
    }

    public ObservableCollection<ReaderTextParagraph> Paragraphs { get; } = [];

    public ObservableCollection<ReaderTextParagraph> Headings { get; } = [];

    public Book? CurrentBook
    {
        get => _currentBook;
        private set => SetProperty(ref _currentBook, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public int CurrentPageIndex
    {
        get => _currentPageIndex;
        private set => SetProperty(ref _currentPageIndex, value);
    }

    public int PageCount => _contentService.PageCount;

    public byte[]? CurrentPageImage
    {
        get => _currentPageImage;
        private set => SetProperty(ref _currentPageImage, value);
    }

    public ReaderContentKind ContentKind
    {
        get => _contentKind;
        private set => SetProperty(ref _contentKind, value);
    }

    public bool IsPagedReader
    {
        get => _isPagedReader;
        private set => SetProperty(ref _isPagedReader, value);
    }

    public ObservableCollection<EpubTocItem> EpubTableOfContents { get; } = [];

    public EpubTocItem? SelectedEpubTocItem
    {
        get => _selectedEpubTocItem;
        private set => SetProperty(ref _selectedEpubTocItem, value);
    }

    public EpubProgress EpubProgress
    {
        get => _epubProgress;
        private set => SetProperty(ref _epubProgress, value);
    }

    public bool IsEpubReader => ContentKind == ReaderContentKind.Epub;

    public bool HasEpubTableOfContents => IsEpubReader && EpubTableOfContents.Count > 0;

    public Uri? CurrentEpubChapterUri => IsEpubReader && _contentService.EpubContent.ChapterCount > 0
        ? new Uri(_contentService.EpubContent.GetChapterUri(EpubProgress.ChapterIndex))
        : null;

    public EpubResource? ReadEpubResource(string uri) => _contentService.EpubContent.ReadResource(uri);

    public async Task SelectEpubTocItemAsync(EpubTocItem? item)
    {
        if (!IsEpubReader || item is null)
        {
            return;
        }

        SelectedEpubTocItem = item;
        EpubProgress = new EpubProgress(item.ChapterIndex, 0, item.Fragment);
        OnPropertyChanged(nameof(CurrentEpubChapterUri));
        await SaveProgressAsync();
    }

    public string GetEpubChapterUri(int chapterIndex, string? fragment = null) =>
        _contentService.EpubContent.GetChapterUri(chapterIndex, fragment);

    public bool TryGetEpubChapterLocation(string uri, out int chapterIndex, out string? fragment) =>
        _contentService.EpubContent.TryGetChapterLocation(uri, out chapterIndex, out fragment);

    public void UpdateEpubProgress(EpubProgress progress)
    {
        if (!IsEpubReader || progress.ChapterIndex < 0
            || progress.ChapterIndex >= _contentService.EpubContent.ChapterCount)
        {
            return;
        }

        EpubProgress = progress with { Fraction = Math.Clamp(progress.Fraction, 0, 1) };
        Progress = (EpubProgress.ChapterIndex + EpubProgress.Fraction)
            / Math.Max(1, _contentService.EpubContent.ChapterCount);
        UpdateCurrentBookProgress();
        UpdateSelectedEpubTocItem();
    }

    public async Task SaveEpubProgressAsync()
    {
        if (CurrentBook?.Format == BookFormat.Epub)
        {
            await SaveProgressAsync();
        }
    }

    public string TxtFontFamilyName
    {
        get => _txtFontFamilyName;
        private set
        {
            if (SetProperty(ref _txtFontFamilyName, value))
            {
                OnPropertyChanged(nameof(TxtFontFamily));
            }
        }
    }

    public FontFamily TxtFontFamily => new(TxtFontFamilyName);

    public double TxtFontSize
    {
        get => _txtFontSize;
        private set
        {
            if (SetProperty(ref _txtFontSize, value))
            {
                OnPropertyChanged(nameof(TxtParagraphLineHeight));
            }
        }
    }

    public double TxtLineSpacing
    {
        get => _txtLineSpacing;
        private set
        {
            if (SetProperty(ref _txtLineSpacing, value))
            {
                OnPropertyChanged(nameof(TxtParagraphLineHeight));
            }
        }
    }

    public double TxtParagraphLineHeight => TxtFontSize * TxtLineSpacing;

    public async Task SetTxtFontFamilyAsync(string fontFamilyName)
    {
        if (string.IsNullOrWhiteSpace(fontFamilyName) || TxtFontFamilyName == fontFamilyName)
        {
            return;
        }

        TxtFontFamilyName = fontFamilyName;
        AppSettingsService.Current.TxtFontFamily = fontFamilyName;
        await AppSettingsService.SaveAsync();
    }

    public async Task SetTxtFontSizeAsync(double fontSize)
    {
        if (fontSize is < 14 or > 32 || TxtFontSize == fontSize)
        {
            return;
        }

        TxtFontSize = fontSize;
        AppSettingsService.Current.TxtFontSize = fontSize;
        await AppSettingsService.SaveAsync();
    }

    public async Task SetTxtLineSpacingAsync(double lineSpacing)
    {
        if (lineSpacing is < 1 or > 2 || TxtLineSpacing == lineSpacing)
        {
            return;
        }

        TxtLineSpacing = lineSpacing;
        AppSettingsService.Current.TxtLineSpacing = lineSpacing;
        await AppSettingsService.SaveAsync();
    }

    //仅读取用户授权的源文件，并将 TXT 解析状态保存在 ViewModel。
    public async Task LoadTextAsync(Book book)
    {
        var file = await _folderAccessService.TryGetFileAsync(book.SourceAccessToken, book.RelativePath);
        if (file is null)
        {
            throw new FileNotFoundException(_resourceLoader.GetString("ReaderPage_Error_RestoreBookFile"));
        }

        await using var stream = await file.OpenStreamForReadAsync();
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream);
        TextContent = DecodeText(memoryStream.ToArray());

        Paragraphs.Clear();
        Headings.Clear();
        var lines = TextContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var paragraph = new ReaderTextParagraph(index, lines[index]);
            Paragraphs.Add(paragraph);
            if (ChapterHeadingPattern.IsMatch(paragraph.Text.Trim()))
            {
                Headings.Add(paragraph);
            }
        }

        SelectedHeading = Headings.FirstOrDefault();
    }

    public async Task<Book?> LoadBookAsync(int bookId)
    {
        IsLoading = true;
        try
        {
            var loadedBook = await DataAccess.GetBookAsync(bookId);
            if (loadedBook is null)
            {
                return null;
            }

            var sharedBook = App.LibraryViewModel.Books.FirstOrDefault(book => book.Id == bookId);
            if (sharedBook is not null)
            {
                sharedBook.ReadingProgress = loadedBook.ReadingProgress;
                sharedBook.DateLastOpened = loadedBook.DateLastOpened;
            }

            CurrentBook = sharedBook ?? loadedBook;

            Progress = CurrentBook.Format == BookFormat.Epub
                ? 0
                : ParseProgress(CurrentBook.ReadingProgress);
            await _contentService.LoadAsync(CurrentBook);
            ContentKind = _contentService.ContentKind;
            IsPagedReader = _contentService.IsPagedContent;
            OnPropertyChanged(nameof(PageCount));
            OnPropertyChanged(nameof(IsEpubReader));
            if (CurrentBook.Format == BookFormat.Text)
            {
                await LoadTextAsync(CurrentBook);
            }
            else
            {
                Paragraphs.Clear();
                Headings.Clear();
            }

            EpubTableOfContents.Clear();
            SelectedEpubTocItem = null;
            if (IsEpubReader)
            {
                foreach (var item in _contentService.EpubContent.TableOfContents)
                {
                    EpubTableOfContents.Add(item);
                }

                EpubProgress = ParseEpubProgress(CurrentBook.ReadingProgress);
                EpubProgress = EpubProgress with
                {
                    ChapterIndex = Math.Clamp(EpubProgress.ChapterIndex, 0,
                        Math.Max(0, _contentService.EpubContent.ChapterCount - 1)),
                    Fraction = 0,
                    Fragment = null
                };
                _contentService.EpubContent.SetInitialProgress(EpubProgress);
                Progress = (EpubProgress.ChapterIndex + EpubProgress.Fraction)
                    / Math.Max(1, _contentService.EpubContent.ChapterCount);
                UpdateSelectedEpubTocItem();
                OnPropertyChanged(nameof(CurrentEpubChapterUri));
                OnPropertyChanged(nameof(HasEpubTableOfContents));
            }
            else
            {
                EpubProgress = new EpubProgress(0, 0, null);
                SelectedEpubTocItem = null;
                OnPropertyChanged(nameof(CurrentEpubChapterUri));
                OnPropertyChanged(nameof(HasEpubTableOfContents));
            }

            if (IsPagedReader)
            {
                CurrentPageIndex = GetPageIndexFromProgress(Progress, PageCount);
                await RenderCurrentPageAsync();
            }
            else
            {
                CurrentPageImage = null;
            }

            var lastOpened = DateTimeOffset.UtcNow;
            await DataAccess.UpdateReadingProgressAsync(CurrentBook.Id, GetPersistedProgress(), lastOpened);
            CurrentBook.DateLastOpened = lastOpened;
            CurrentBook.ReadingProgress = GetPersistedProgress();
            UpdateSharedBookProgress(CurrentBook);
            return CurrentBook;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<bool> NavigatePageAsync(int direction)
    {
        if (!IsPagedReader)
        {
            return false;
        }

        var target = CurrentPageIndex + Math.Sign(direction);
        if (target < 0 || target >= PageCount)
        {
            return false;
        }

        CurrentPageIndex = target;
        await RenderCurrentPageAsync();
        await SaveProgressAsync();
        return true;
    }

    public async Task<bool> SetPageNumberAsync(double pageNumber)
    {
        if (!IsPagedReader || double.IsNaN(pageNumber) || pageNumber < 1 || pageNumber > PageCount
            || pageNumber != Math.Truncate(pageNumber))
        {
            return false;
        }

        var pageIndex = (int)pageNumber - 1;
        if (pageIndex == CurrentPageIndex)
        {
            return true;
        }

        CurrentPageIndex = pageIndex;
        await RenderCurrentPageAsync();
        await SaveProgressAsync();
        return true;
    }

    public async Task UpdateScrollProgressAsync(double progress)
    {
        if (CurrentBook is null || IsPagedReader)
        {
            return;
        }

        Progress = Math.Clamp(progress, 0, 1);
    }

    public void SetScrollProgress(double progress)
    {
        if (CurrentBook is not null && !IsPagedReader)
        {
            Progress = Math.Clamp(progress, 0, 1);
            UpdateCurrentBookProgress();
        }
    }

    public async Task SaveProgressAsync()
    {
        await _progressSaveGate.WaitAsync();
        try
        {
            if (CurrentBook is null)
            {
                return;
            }

            var lastOpened = DateTimeOffset.UtcNow;
            var progressValue = GetPersistedProgress();
            CurrentBook.ReadingProgress = progressValue;
            CurrentBook.DateLastOpened = lastOpened;
            UpdateSharedBookProgress(CurrentBook);
            await DataAccess.UpdateReadingProgressAsync(CurrentBook.Id, progressValue, lastOpened);
        }
        finally
        {
            _progressSaveGate.Release();
        }
    }

    private void UpdateCurrentBookProgress()
    {
        if (CurrentBook is null)
        {
            return;
        }

        CurrentBook.ReadingProgress = GetPersistedProgress();
        UpdateSharedBookProgress(CurrentBook);
    }

    public async Task SaveTextProgressAsync(double progress)
    {
        if (CurrentBook is null || CurrentBook.Format != BookFormat.Text)
        {
            return;
        }

        SetScrollProgress(progress);
        await SaveProgressAsync();
    }

    private static void UpdateSharedBookProgress(Book currentBook)
    {
        var sharedBook = App.LibraryViewModel.Books.FirstOrDefault(book => book.Id == currentBook.Id);
        if (sharedBook is not null)
        {
            sharedBook.ReadingProgress = currentBook.ReadingProgress;
            sharedBook.DateLastOpened = currentBook.DateLastOpened;
        }
    }

    public void DisposeContent() => _contentService.Dispose();

    private string GetPersistedProgress() => CurrentBook?.Format == BookFormat.Epub
        ? JsonSerializer.Serialize(new EpubPersistedProgress(
            EpubProgress.ChapterIndex,
            Math.Max(1, _contentService.EpubContent.ChapterCount)))
        : FormatProgress(Progress);

    private sealed record EpubPersistedProgress(int ChapterIndex, int ChapterCount);

    private static EpubProgress ParseEpubProgress(string? value)
    {
        try
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var chapterIndex))
            {
                return new EpubProgress(Math.Max(0, chapterIndex), 0, null);
            }

            var legacyProgress = JsonSerializer.Deserialize<EpubProgress>(value ?? string.Empty);
            return legacyProgress is null
                ? new EpubProgress(0, 0, null)
                : new EpubProgress(Math.Max(0, legacyProgress.ChapterIndex), 0, null);
        }
        catch (JsonException)
        {
            return new EpubProgress(0, ParseProgress(value), null);
        }
    }

    private void UpdateSelectedEpubTocItem()
    {
        if (SelectedEpubTocItem?.ChapterIndex == EpubProgress.ChapterIndex)
        {
            var selectedFragmentMatch = EpubTableOfContents.LastOrDefault(item =>
                item.ChapterIndex == EpubProgress.ChapterIndex
                && string.Equals(item.Fragment, EpubProgress.Fragment, StringComparison.OrdinalIgnoreCase));
            if (selectedFragmentMatch is null)
            {
                return;
            }

            SelectedEpubTocItem = selectedFragmentMatch;
            return;
        }

        var exactMatch = EpubTableOfContents.LastOrDefault(item =>
            item.ChapterIndex == EpubProgress.ChapterIndex
            && string.Equals(item.Fragment, EpubProgress.Fragment, StringComparison.OrdinalIgnoreCase));
        if (exactMatch is not null)
        {
            SelectedEpubTocItem = exactMatch;
            return;
        }

        var sameChapterItem = EpubTableOfContents.LastOrDefault(item =>
            item.ChapterIndex == EpubProgress.ChapterIndex);
        if (sameChapterItem is not null)
        {
            SelectedEpubTocItem = sameChapterItem;
            return;
        }

        SelectedEpubTocItem = EpubTableOfContents.LastOrDefault(item =>
            item.ChapterIndex <= EpubProgress.ChapterIndex);
    }

    private async Task RenderCurrentPageAsync()
    {
        var imageData = await _contentService.ReadPageAsync(CurrentPageIndex);
        Progress = GetProgressFromPageIndex(CurrentPageIndex, PageCount);
        CurrentPageImage = imageData;
    }

    private static int GetPageIndexFromProgress(double progress, int pageCount) =>
        pageCount <= 1 ? 0 : Math.Clamp((int)Math.Round(progress * (pageCount - 1)), 0, pageCount - 1);

    private static double GetProgressFromPageIndex(int pageIndex, int pageCount) =>
        pageCount <= 1 ? 0 : (double)pageIndex / (pageCount - 1);

    private static double ParseProgress(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var progress)
            ? Math.Clamp(progress, 0, 1)
            : 0;

    private static string FormatProgress(double progress) =>
        progress.ToString("0.########", CultureInfo.InvariantCulture);

    private static string DecodeText(byte[] bytes)
    {
        if (HasPrefix(bytes, 0xEF, 0xBB, 0xBF))
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (HasPrefix(bytes, 0xFF, 0xFE, 0x00, 0x00))
        {
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        }

        if (HasPrefix(bytes, 0xFE, 0xFF))
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (HasPrefix(bytes, 0x00, 0x00, 0xFE, 0xFF))
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false)
                .GetString(bytes, 4, bytes.Length - 4);
        }

        if (HasPrefix(bytes, 0xFF, 0xFE))
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (LooksLikeUtf16WithoutBom(bytes, littleEndian: true))
        {
            return Encoding.Unicode.GetString(bytes);
        }

        if (LooksLikeUtf16WithoutBom(bytes, littleEndian: false))
        {
            return Encoding.BigEndianUnicode.GetString(bytes);
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(54936).GetString(bytes);
        }
    }

    private static bool LooksLikeUtf16WithoutBom(byte[] bytes, bool littleEndian)
    {
        if (bytes.Length < 4)
        {
            return false;
        }

        var zeroBytes = 0;
        var expectedZeroBytes = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] == 0)
            {
                zeroBytes++;
                if ((index % 2 == (littleEndian ? 1 : 0)))
                {
                    expectedZeroBytes++;
                }
            }
        }

        return expectedZeroBytes >= bytes.Length / 4 && zeroBytes == expectedZeroBytes;
    }

    private static bool HasPrefix(byte[] bytes, params byte[] prefix)
    {
        if (bytes.Length < prefix.Length)
        {
            return false;
        }

        for (var index = 0; index < prefix.Length; index++)
        {
            if (bytes[index] != prefix[index])
            {
                return false;
            }
        }

        return true;
    }
}

public sealed record ReaderTextParagraph(int Index, string Text);
