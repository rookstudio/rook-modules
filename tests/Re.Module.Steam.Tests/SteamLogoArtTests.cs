using FluentAssertions;
using SkiaSharp;

namespace Re.Module.Steam.Tests;

public sealed class SteamLogoArtTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-logo-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ConvertsOpaquePixelsToHalfBlockArt()
    {
        var path = Save("logo.png", canvas =>
        {
            using var paint = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(new SKRect(1, 1, 3, 3), paint);
        });

        var art = SteamLogoArt.FromFile(path);

        art.Should().NotBeNull();
        var text = string.Concat(art!.Lines.SelectMany(line => line.Runs).Select(run => run.Text));
        text.Should().Contain("\u2588");
        text.Should().NotContain(" ");
    }

    [Fact]
    public void FullyTransparentAndMissingImagesFallBack()
    {
        var path = Save("empty.png", _ => { });

        SteamLogoArt.FromFile(path).Should().BeNull();
        SteamLogoArt.FromFile(Path.Combine(_root, "missing.png")).Should().BeNull();
        SteamLogoArt.FromFile(null).Should().BeNull();
    }

    private string Save(string name, Action<SKCanvas> draw)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        using var bitmap = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(SKColors.Transparent);
        using (var canvas = new SKCanvas(bitmap))
        {
            draw(canvas);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }
}
