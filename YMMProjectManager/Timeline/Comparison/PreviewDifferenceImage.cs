using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace YMMProjectManager.Application.PreviewComparison;

internal sealed record PreviewDifferenceImage(BitmapSource Image, PreviewImageMetrics Metrics)
{
    private const int BytesPerPixel = 4;
    private const int MaxBytes = 64 * 1024 * 1024;

    internal static PreviewDifferenceImage Create(BitmapSource original, BitmapSource current, CancellationToken token,
        byte[]? originalBgra32 = null, byte[]? currentBgra32 = null)
    {
        token.ThrowIfCancellationRequested();
        int width = original.PixelWidth;
        int height = original.PixelHeight;
        if (current.PixelWidth != width || current.PixelHeight != height)
            throw new InvalidDataException("元と現の解像度が異なるため、差分画像を表示できません。");

        int size = GetBufferSize(width, height);
        return Create(width, height, originalBgra32 ?? CopyBgra32(original, size, token),
            currentBgra32 ?? CopyBgra32(current, size, token), token);
    }

    internal static PreviewDifferenceImage Create(int width, int height, byte[] original, byte[] current,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int size = GetBufferSize(width, height);
        if (original.Length != size || current.Length != size)
            throw new InvalidDataException("差分画像の画素データを確認できませんでした。");
        var mask = new byte[size];
        var metrics = PreviewFrameComparison.ComparePixels(width, height, original, current, token, mask,
            ignoreTransparentRgb: true);
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, mask, width * BytesPerPixel);
        image.Freeze();
        return new(image, metrics);
    }

    internal static string FormatChangedPercentage(double percentage) =>
        percentage is > 0 and < 0.0001 ? $"<{0.0001:0.####}%" : $"{percentage:0.####}%";

    private static int GetBufferSize(int width, int height)
    {
        long pixels = (long)width * height;
        if (width <= 0 || height <= 0 || pixels > MaxBytes / BytesPerPixel)
            throw new InvalidDataException("画像のサイズが差分表示の上限を超えています。");
        return (int)pixels * BytesPerPixel;
    }

    private static byte[] CopyBgra32(BitmapSource image, int size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bgra = image.Format == PixelFormats.Bgra32
            ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[size];
        bgra.CopyPixels(pixels, bgra.PixelWidth * BytesPerPixel, 0);
        token.ThrowIfCancellationRequested();
        return pixels;
    }
}
