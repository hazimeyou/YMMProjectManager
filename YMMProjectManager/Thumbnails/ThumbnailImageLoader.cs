using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;

namespace YMMProjectManager.Infrastructure.Output;

/// <summary>
/// サムネイル PNG を WPF で表示可能な ImageSource として非同期読み込みします。
/// </summary>
//CSJ,class=ThumbnailImageLoader,サムネイル画像読み込み
public static class ThumbnailImageLoader
{
    //CSJ,method=LoadAsync,読み込む（非同期）
    public static Task<ImageSource?> LoadAsync(string path, FileLogger logger)
    {
        //CSJ,variable=fullPath,完全パス
        var fullPath = Path.GetFullPath(path);

        return LoadCoreAsync(fullPath, logger);
    }

    //CSJ,method=LoadCoreAsync,中核を読み込む（非同期）
    private static async Task<ImageSource?> LoadCoreAsync(string path, FileLogger logger)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return await Task.Run(() =>
            {
                using var folder = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(path)!, enforceShare: true);
                using var image = OwnedFilePublication.OpenOrdinaryPath(path, expectDirectory: false, allowRename: false);
                ThumbnailCacheMaintenance.VerifyListFrame(path, image, ThumbnailGalleryCache.MaxEncodedBytes);
                return (ImageSource?)ThumbnailGalleryCache.ReadImage(image);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Error($"Thumbnail load failed: {path}", ex);
            return null;
        }
    }
}
