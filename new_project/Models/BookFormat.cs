namespace new_project.Models;

//扫描结果和阅读器共同使用的书籍格式标识。
public enum BookFormat
{
    //无法识别或尚无格式信息。
    Unknown,
    //普通文本内容。
    Text,
    //由目录或压缩包图片构成的连续内容。
    ImageCollection,
    //PDF 文档。
    Pdf,
    //EPUB 电子书。
    Epub
}
