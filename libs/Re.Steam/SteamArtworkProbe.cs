using SkiaSharp;

namespace Re.Steam;

/// <summary>Validate cache roles from the image header. Only unusually compact images
/// need a pixel check for the blank or tiled placeholders left by the client.</summary>
internal static class SteamArtworkProbe
{
    internal static string? ResolveRole(string path, string kind)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var file = File.OpenRead(path);
            var length = file.Length;
            if (length is <= 0 or > 16 * 1024 * 1024) return null;
            using var codec = SKCodec.Create(file);
            if (codec is null) return null;
            var width = codec.Info.Width;
            var height = codec.Info.Height;
            if (width is <= 0 or > 4096 || height is <= 0 or > 4096) return null;
            var role = kind switch
            {
                SteamArtworkKind.Logo => kind,
                SteamArtworkKind.Capsule or SteamArtworkKind.Header when width != height =>
                    width > height ? SteamArtworkKind.Header : SteamArtworkKind.Capsule,
                SteamArtworkKind.Hero when width > height => kind,
                SteamArtworkKind.Icon when width == height && width >= 16 => kind,
                _ => null,
            };
            if (role is null || length * 20 >= width * height) return role;
            using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
            return IsPlaceholder(bitmap) ? null : role;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsPlaceholder(SKBitmap bitmap)
    {
        var first = bitmap.GetPixel(0, 0);
        var block = 1;
        while (block < bitmap.Width && bitmap.GetPixel(block, 0) == first) block++;
        var second = block == bitmap.Width ? first : bitmap.GetPixel(block, 0);
        if (first != second && (block * 2 > bitmap.Width || block * 2 > bitmap.Height)) return false;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var expected = ((x / block + y / block) & 1) == 0 ? first : second;
            if (bitmap.GetPixel(x, y) != expected) return false;
        }
        return true;
    }
}
