using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.AccessCache;

namespace new_project.Services;

public sealed class FolderAccessService
{
    //使用 Windows FutureAccessList 保存用户明确授权的目录引用。
    public string AddToFutureAccessList(StorageFolder folder)
    {
        return StorageApplicationPermissions.FutureAccessList.Add(folder);
    }

    public async Task<StorageFolder?> TryGetFolderAsync(string? token)
    {
        //空令牌表示旧数据或未完成授权，直接作为不可访问处理。
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            return await StorageApplicationPermissions.FutureAccessList.GetFolderAsync(token);
        }
        catch (UnauthorizedAccessException)
        {
            //授权被撤销时不向调用方泄露平台异常。
            return null;
        }
        catch (Exception exception) when (exception.HResult == unchecked((int)0x80070002))
        {
            return null;
        }
    }

    public async Task<StorageFile?> TryGetFileAsync(string? folderToken, string relativePath)
    {
        //仅从授权目录和经过校验的相对路径解析文件。
        if (string.IsNullOrWhiteSpace(folderToken) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            var segments = SplitRelativePath(relativePath);
            //拒绝空路径或不安全的路径段，防止跳出授权文件夹。
            if (segments.Count == 0)
            {
                return null;
            }

            var folder = await StorageApplicationPermissions.FutureAccessList.GetFolderAsync(folderToken);
            for (var index = 0; index < segments.Count - 1; index++)
            {
                folder = await folder.GetFolderAsync(segments[index]);
            }

            return await folder.GetFileAsync(segments[^1]);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception exception) when (exception.HResult == unchecked((int)0x80070002))
        {
            return null;
        }
    }

    private static IReadOnlyList<string> SplitRelativePath(string relativePath)
    {
        //统一分隔符并拒绝点路径段，不允许相对路径穿越目录边界。
        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                return [];
            }
        }

        return segments;
    }
}
