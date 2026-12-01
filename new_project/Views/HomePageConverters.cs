using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using new_project.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Windows.ApplicationModel.Resources;

namespace new_project.Views;

//将收藏布尔值映射为 WinUI 收藏/未收藏图标字形。
public sealed partial class FavoriteGlyphConverter : IValueConverter
{
    //OneWay 绑定转换入口。
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        //WinUI 字形分别对应已收藏和未收藏状态。
        return value is true ? "\uE735" : "\uE734";
    }

    //图标不回写业务状态，拒绝双向转换。
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotSupportedException();
    }
}

//构造卡片提示文本，汇总标题、阅读进度和最近阅读时间。
public sealed partial class BookTooltipConverter : IValueConverter
{
    //提示文本使用本地化资源。
    private static readonly ResourceLoader ResourceLoader = ResourceLoader.GetForViewIndependentUse();

    //根据 Book 模型构造多行提示；非 Book 值返回空文本。
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        //只有 Book 实例包含构造提示文本所需的字段。
        if (value is not Book book)
        {
            return string.Empty;
        }

        var lines = new List<string> { book.Title };
        //进度只在大于零时显示，百分比使用当前区域格式。
        var progress = ReadingProgressValue.Parse(book);
        if (progress > 0)
        {
            lines.Add(string.Format(
                CultureInfo.CurrentCulture,
                ResourceLoader.GetString("HomePage_BookToolTip_ReadingProgress"),
                progress.ToString("P0", CultureInfo.CurrentCulture)));
        }

        //存在最后阅读时间时补充相对时间或日期。
        if (book.DateLastOpened.HasValue)
        {
            lines.Add(GetLastOpenedText(book.DateLastOpened.Value));
        }

        return string.Join(Environment.NewLine, lines);
    }

    //该提示转换器为单向显示用途。
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotSupportedException();
    }

    //按时间跨度选择完整日期、小时、分钟或“刚刚”文案。
    private static string GetLastOpenedText(DateTimeOffset dateLastOpened)
    {
        var elapsed = DateTimeOffset.UtcNow - dateLastOpened.ToUniversalTime();
        if (elapsed.TotalDays >= 1)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                ResourceLoader.GetString("HomePage_BookToolTip_LastOpened"),
                dateLastOpened.ToLocalTime().ToString(
                    ResourceLoader.GetString("HomePage_BookToolTip_DateFormat"),
                    CultureInfo.CurrentCulture));
        }

        if (elapsed.TotalHours >= 1)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                ResourceLoader.GetString("HomePage_BookToolTip_LastOpenedHours"),
                Math.Floor(elapsed.TotalHours));
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                ResourceLoader.GetString("HomePage_BookToolTip_LastOpenedMinutes"),
                Math.Floor(elapsed.TotalMinutes));
        }

        return ResourceLoader.GetString("HomePage_BookToolTip_LastOpenedWithinMinute");
    }
}

//将进度值转换为进度条是否可见的 WinUI Visibility。
public sealed partial class ReadingProgressVisibilityConverter : IValueConverter
{
    //接受 double 或数据库文本格式进度。
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return ReadingProgressValue.Parse(value) > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    //Visibility 仅用于展示，不支持回写进度值。
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotSupportedException();
    }
}

//将 0 到 1 的进度映射为 ProgressBar 所需的百分比数值。
public sealed partial class ReadingProgressConverter : IValueConverter
{
    //钳制有效范围后转换为 0 到 100。
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return ReadingProgressValue.Parse(value) * 100;
    }

    //进度条只负责呈现，不反向修改阅读进度。
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotSupportedException();
    }
}

internal static class ReadingProgressValue
{
    public static double Parse(object? value)
    {
        if (value is Book { Format: BookFormat.Epub } epubBook)
        {
            return ParseEpubProgress(epubBook.ReadingProgress);
        }

        if (value is Book book)
        {
            return ParseFraction(book.ReadingProgress);
        }

        if (value is string text && TryParseEpubProgress(text, out var epubProgress))
        {
            return epubProgress;
        }

        return value is double progress
            ? Math.Clamp(progress, 0, 1)
            : ParseFraction(value?.ToString());
    }

    private static double ParseEpubProgress(string? value)
    {
        return value is not null && TryParseEpubProgress(value, out var progress)
            ? progress
            : 0;
    }

    private static bool TryParseEpubProgress(string value, out double progress)
    {
        progress = 0;

        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var hasChapterIndex = root.TryGetProperty("ChapterIndex", out var chapterElement);
            var hasChapterCount = root.TryGetProperty("ChapterCount", out var countElement);
            if (!hasChapterIndex && !hasChapterCount)
            {
                return false;
            }

            if (!hasChapterIndex
                || !chapterElement.TryGetInt32(out var chapterIndex)
                || !hasChapterCount
                || !countElement.TryGetInt32(out var chapterCount)
                || chapterIndex < 0 || chapterCount <= 0 || chapterIndex >= chapterCount)
            {
                return true;
            }

            progress = (double)(chapterIndex + 1) / chapterCount;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static double ParseFraction(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var progress)
            ? Math.Clamp(progress, 0, 1)
            : 0;
}
