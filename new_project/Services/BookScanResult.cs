using new_project.Models;
using System.Collections.Generic;

namespace new_project.Services;

//目录扫描阶段的不可变结果，后续由书库层转换并持久化为 Book。
public sealed class BookScanResult
{
    //扫描器识别出的格式与用于显示的标题。
    public BookFormat Format { get; init; }
    public string Title { get; init; } = string.Empty;
    //源项目路径及其相对授权目录的定位信息，用于后续重新打开源内容。
    public string BookPath { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    //压缩包内单项书籍的条目位置；普通文件书籍为空。
    public string? ArchiveEntryPath { get; init; }
    //恢复源文件夹访问所需的授权令牌。
    public string? SourceAccessToken { get; init; }
    //已解析或后续生成的封面缓存路径，以及源封面相对路径。
    public string? CoverPath { get; init; }
    public string? CoverRelativePath { get; init; }
    //图片目录的绝对路径与相对路径清单。
    public IReadOnlyList<string> ImagePaths { get; init; } = [];
    public IReadOnlyList<string> ImageRelativePaths { get; init; } = [];
    //压缩图片书在归档中的页面条目路径，顺序决定阅读顺序。
    public IReadOnlyList<string> ArchiveImageEntryPaths { get; init; } = [];
}
