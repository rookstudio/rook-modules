using SkiaSharp;

namespace Re.Module.Steam.Tests;

/// <summary>Writes real small PNG/JPEG fixtures through Skia so Steam artwork tests exercise the
/// same image headers and pixels that the live cache contains.</summary>
internal static class SteamArtImages
{
    internal enum Pattern
    {
        Gradient,
        Wordmark,
        Checkerboard,
        Solid,
        Transparent,
    }

    internal static void WritePng(
        string path,
        int width,
        int height,
        Pattern pattern = Pattern.Gradient) =>
        Write(path, width, height, pattern, SKEncodedImageFormat.Png);

    internal static void WriteJpeg(string path, int width, int height) =>
        Write(path, width, height, Pattern.Gradient, SKEncodedImageFormat.Jpeg);

    private static void Write(
        string path,
        int width,
        int height,
        Pattern pattern,
        SKEncodedImageFormat format)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var color = pattern switch
                {
                    Pattern.Wordmark => x >= width / 16 && x < width * 5 / 16
                        && y >= height / 7 && y < height * 6 / 7
                        && (x / 8 + y / 8) % 2 == 0
                            ? new SKColor((byte)(x % 200), (byte)(y % 200), 230, 255)
                            : new SKColor(0, 0, 0, 0),
                    Pattern.Checkerboard => (x / 16 + y / 16) % 2 == 0
                        ? new SKColor(230, 230, 230, 255)
                        : new SKColor(190, 190, 190, 255),
                    Pattern.Solid => new SKColor(40, 40, 40, 255),
                    Pattern.Transparent => new SKColor(0, 0, 0, 0),
                    _ => new SKColor(
                        (byte)((x * 7 + y * 3) % 256),
                        (byte)((x * 3 + y * 5) % 256),
                        (byte)((x + y) % 256),
                        255),
                };
                bitmap.SetPixel(x, y, color);
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        File.WriteAllBytes(path, data.ToArray());
    }
}
