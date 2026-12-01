using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.IO;

namespace new_project.Models;

public partial class Book : ObservableObject
{
    //数据库主键，用于书籍收藏、书单关联和阅读进度的持久化。
    public int Id { get; set; }
    //书籍标题会绑定到卡片和阅读器窗口标题。
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TooltipBindingSource))]
    public partial string Title { get; set; } = string.Empty;
    //封面缓存路径发生变化时通知图片控件重新加载。
    private string? coverPath;
    public string? CoverPath
    {
        get => coverPath;
        set
        {
            if (SetProperty(ref coverPath, value))
            {
                OnPropertyChanged(nameof(DisplayCoverPath));
            }
        }
    }
    public string DisplayCoverPath => !string.IsNullOrWhiteSpace(CoverPath)
        ? CoverPath
        : $"ms-appx:///Public/Static/{Format switch
        {
            BookFormat.Text => "TXT",
            BookFormat.Epub => "EPUB",
            BookFormat.Pdf => "PDF",
            BookFormat.ImageCollection when Path.GetExtension(BookPath).Equals(".zip", StringComparison.OrdinalIgnoreCase) => "ZIP",
            BookFormat.ImageCollection => "IMAGE",
            _ => "IMAGE"
        }}.png";
    public BookFormat Format
    {
        get => _format;
        set
        {
            if (SetProperty(ref _format, value))
            {
                OnPropertyChanged(nameof(DisplayCoverPath));
            }
        }
    }
    private BookFormat _format;
    //以字符串保留不同阅读格式所需的进度表示。
    private string? readingProgress;
    public string? ReadingProgress
    {
        get => readingProgress;
        set
        {
            if (SetProperty(ref readingProgress, value))
            {
                OnPropertyChanged(nameof(TooltipBindingSource));
            }
        }
    }
    //书籍首次进入本地书库的 UTC 时间。
    public DateTimeOffset DateAdded { get; set; }
    //最近一次打开时间，用于首页排序和阅读状态展示。
    private DateTimeOffset? dateLastOpened;
    public DateTimeOffset? DateLastOpened
    {
        get => dateLastOpened;
        set
        {
            if (SetProperty(ref dateLastOpened, value))
            {
                OnPropertyChanged(nameof(TooltipBindingSource));
            }
        }
    }
    //通过显式依赖属性通知让整个 Book 作为转换器输入时也能触发重新计算。
    public Book TooltipBindingSource => this;
    //书籍的存储键或源路径；用户源文件始终只读。
    public string BookPath { get; set; } = string.Empty;
    //通过 FutureAccessList 授权目录重新定位文件所需的相对路径。
    public string RelativePath { get; set; }
    //书籍来自压缩包内部条目时保存其路径，否则为空。
    public string? ArchiveEntryPath { get; set; }
    //恢复源文件夹访问权限的令牌；无法访问时允许为空。
    public string? SourceAccessToken { get; set; }
    //图片文件夹封面的相对路径，用于后续重新定位封面源文件。
    public string? CoverRelativePath { get; set; }
    //压缩图片书的内部图片路径列表，以 JSON 形式持久化。
    public string? ArchiveImageEntryPathsJson { get; set; }
    //驱动阅读器选择相应的内容解析方式。
    //收藏状态通过属性变更通知刷新收藏页投影。
    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    //创建书籍实体并初始化来源、格式及默认阅读状态。
    public Book(
        int id,
        string title,
        string bookPath,
        BookFormat format = BookFormat.Text,
        string? sourceAccessToken = null,
        string relativePath = "")
    {
        //拒绝无效的核心标识，避免创建无法展示或定位的书籍记录。
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(bookPath);

        Id = id;
        Title = title;
        //统一使用 UTC 时间，保证跨时区存取和排序一致。
        DateAdded = DateTimeOffset.UtcNow;
        BookPath = bookPath;
        RelativePath = relativePath;
        SourceAccessToken = sourceAccessToken;
        Format = format;
        //新书从零进度、非收藏状态开始。
        ReadingProgress = "0";
        IsFavorite = false;
    }
    [RelayCommand]
    private void SetFavorite()
    {
        //该轻量命令仅切换内存状态；需要持久化的页面操作应调用 BooksViewModel。
        IsFavorite = !IsFavorite;
    }
}