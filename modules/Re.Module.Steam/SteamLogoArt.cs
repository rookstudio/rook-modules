using Re.Product;
using SkiaSharp;

namespace Re.Module.Steam;

/// <summary>Converts a locally cached Steam image into fetch-page art. The converter only reads the
/// file Steam downloaded; it never fetches or writes artwork. A missing, malformed, oversized or
/// fully transparent image returns null so the page keeps the generated block-letter fallback.</summary>
internal static class SteamLogoArt
{
    private const int MaxColumns = 32;
    private const int MaxRows = 16;
    private const int MaxDimension = 4096;
    private const long MaxBytes = 8 * 1024 * 1024;

    // Ignore barely visible antialiasing fringes; the terminal has no alpha channel, so a fringe
    // would otherwise become an opaque grey halo around the mark.
    private const byte VisibleAlpha = 96;

    internal static FetchArt? FromFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            using var source = File.OpenRead(path);
            if (source.Length is <= 0 or > MaxBytes)
                return null;
            using var codec = SKCodec.Create(source);
            if (codec is null)
                return null;

            var info = codec.Info;
            if (info.Width is <= 0 or > MaxDimension || info.Height is <= 0 or > MaxDimension)
                return null;

            using var bitmap = new SKBitmap(
                info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
                return null;

            return Build(bitmap);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A cache image is optional decoration. A decoder failure must not take down a status
            // page, so the caller falls back to block letters.
            return null;
        }
    }

    private static FetchArt? Build(SKBitmap bitmap)
    {
        var (left, top, width, height) = Bounds(bitmap);
        if (width <= 0 || height <= 0)
            return null;

        var scale = Math.Min(
            (double)MaxColumns / width,
            (double)(MaxRows * 2) / height);
        var columns = Math.Clamp((int)Math.Round(width * scale), 1, MaxColumns);
        var rows = Math.Clamp((int)Math.Round(height * scale / 2), 1, MaxRows);

        var lines = new List<FetchArtLine>(rows);
        for (var y = 0; y < rows; y++)
        {
            var runs = new List<FetchArtRun>(columns);
            for (var x = 0; x < columns; x++)
            {
                var upper = Sample(bitmap, left, top, width, height, x, y * 2, columns, rows * 2);
                var lower = Sample(
                    bitmap, left, top, width, height, x, y * 2 + 1, columns, rows * 2);
                var cell = Cell(upper, lower);
                if (runs.Count > 0
                    && runs[^1].Color == cell.Color
                    && runs[^1].Background == cell.Background)
                {
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + cell.Text };
                }
                else
                {
                    runs.Add(cell);
                }
            }

            TrimTrailingBlank(runs);
            lines.Add(new FetchArtLine(runs));
        }

        while (lines.Count > 0 && lines[0].Runs.Count == 0)
            lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Runs.Count == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines.Count == 0 ? null : new FetchArt(lines);
    }

    /// <summary>The opaque bounding box, so transparent padding around a logo does not shrink the
    /// mark into a corner of the emblem area.</summary>
    private static (int Left, int Top, int Width, int Height) Bounds(SKBitmap bitmap)
    {
        var left = bitmap.Width;
        var top = bitmap.Height;
        var right = -1;
        var bottom = -1;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            if (bitmap.GetPixel(x, y).Alpha < VisibleAlpha)
                continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);
        }

        return right < left || bottom < top
            ? (0, 0, 0, 0)
            : (left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>One half-block's colour: the alpha-weighted average of a small sample of the source
    /// region, or null when the region is effectively transparent.</summary>
    private static SKColor? Sample(
        SKBitmap bitmap,
        int left,
        int top,
        int width,
        int height,
        int x,
        int y,
        int columns,
        int rows)
    {
        var fromX = left + (int)((long)x * width / columns);
        var toX = left + (int)((long)(x + 1) * width / columns);
        var fromY = top + (int)((long)y * height / rows);
        var toY = top + (int)((long)(y + 1) * height / rows);
        toX = Math.Max(fromX + 1, toX);
        toY = Math.Max(fromY + 1, toY);

        // Four samples per axis are plenty at a 32-cell target and keep a large logo cheap to
        // decode; the source is never resampled into a second full-size bitmap.
        var stepX = Math.Max(1, (toX - fromX) / 4);
        var stepY = Math.Max(1, (toY - fromY) / 4);
        long alpha = 0;
        long red = 0;
        long green = 0;
        long blue = 0;
        long count = 0;
        for (var sampleY = fromY; sampleY < toY; sampleY += stepY)
        for (var sampleX = fromX; sampleX < toX; sampleX += stepX)
        {
            var pixel = bitmap.GetPixel(sampleX, sampleY);
            if (pixel.Alpha == 0)
                continue;
            alpha += pixel.Alpha;
            red += pixel.Red * pixel.Alpha;
            green += pixel.Green * pixel.Alpha;
            blue += pixel.Blue * pixel.Alpha;
            count++;
        }

        if (count == 0 || alpha / count < VisibleAlpha)
            return null;
        return new SKColor(
            (byte)(red / alpha),
            (byte)(green / alpha),
            (byte)(blue / alpha));
    }

    private static FetchArtRun Cell(SKColor? upper, SKColor? lower)
    {
        var upperHex = upper is { } top ? Hex(top) : null;
        var lowerHex = lower is { } bottom ? Hex(bottom) : null;
        return (upperHex, lowerHex) switch
        {
            (null, null) => new FetchArtRun(" "),
            (null, _) => new FetchArtRun("\u2584", lowerHex),
            (_, null) => new FetchArtRun("\u2580", upperHex),
            _ when upperHex == lowerHex => new FetchArtRun("\u2588", upperHex),
            _ => new FetchArtRun("\u2580", upperHex) { Background = lowerHex },
        };
    }

    private static string Hex(SKColor color) => $"#{color.Red:x2}{color.Green:x2}{color.Blue:x2}";

    private static void TrimTrailingBlank(List<FetchArtRun> runs)
    {
        while (runs.Count > 0
            && runs[^1].Color is null
            && runs[^1].Background is null)
        {
            var text = runs[^1].Text.TrimEnd(' ');
            if (text.Length == 0)
            {
                runs.RemoveAt(runs.Count - 1);
                continue;
            }

            runs[^1] = runs[^1] with { Text = text };
            return;
        }
    }
}
