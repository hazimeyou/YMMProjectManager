using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using YMMProjectManager.Infrastructure;

namespace YMMProjectManager.Application.PreviewComparison;

internal sealed record ExportedFrameComparison(BitmapSource Original, BitmapSource Current,
    BitmapSource Difference, PreviewImageMetrics Metrics)
{
    private const int MaxPixels = 4096 * 2160;
    private const long MaxFileBytes = 64 * 1024 * 1024;

    internal static ExportedFrameComparison Read(string originalPath, string currentPath, CancellationToken token)
    {
        var original = LoadPng(originalPath, token);
        var current = LoadPng(currentPath, token);
        if (current.Width != original.Width || current.Height != original.Height)
            throw new InvalidDataException("画像の縦横サイズが異なります。同じ解像度で書き出してください。");

        int stride = original.Width * 4;
        var difference = PreviewDifferenceImage.Create(original.Width, original.Height,
            original.Pixels, current.Pixels, token);
        // Copy to independent bitmaps before releasing the worker thread.
        return new(CreateImage(original.Pixels), CreateImage(current.Pixels), difference.Image, difference.Metrics);

        BitmapSource CreateImage(byte[] pixels)
        {
            var image = BitmapSource.Create(original.Width, original.Height, 96, 96,
                PixelFormats.Bgra32, null, pixels, stride);
            image.Freeze();
            return image;
        }
    }

    private static (int Width, int Height, byte[] Pixels) LoadPng(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var fullPath = ComparisonFilePaths.GetLocalFile(path);
        if (!string.Equals(Path.GetExtension(fullPath), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("書き出したPNG画像を選択してください。");

        using var directory = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(fullPath)!, enforceShare: true);
        using var file = new FileStream(OwnedFilePublication.OpenOrdinaryPath(fullPath,
            expectDirectory: false, allowRename: false), FileAccess.Read);
        if (file.Length > MaxFileBytes)
            throw new InvalidDataException("64 MiB 以下のPNG画像を指定してください。");
        var decoder = new PngBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        if (decoder.Frames.Count != 1)
            throw new InvalidDataException("1枚のフレームを格納したPNG画像を指定してください。");
        var frame = decoder.Frames[0];
        token.ThrowIfCancellationRequested();
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 || (long)frame.PixelWidth * frame.PixelHeight > MaxPixels)
            throw new InvalidDataException("画像の画素数が上限（4,096 × 2,160画素相当）を超えています。");

        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = frame.PixelWidth * 4;
        var pixels = new byte[stride * frame.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        token.ThrowIfCancellationRequested();
        return (frame.PixelWidth, frame.PixelHeight, pixels);
    }
}
