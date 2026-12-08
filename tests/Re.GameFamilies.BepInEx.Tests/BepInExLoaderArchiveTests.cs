namespace Re.GameFamilies.BepInEx.Tests;

public sealed class BepInExLoaderArchiveTests
{
    [Fact]
    public void ReadsTheWrapperAndDropsRootDocumentation()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInExPack/BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("BepInExPack/BepInEx/config/BepInEx.cfg", [2]),
            ("BepInExPack/doorstop_config.ini", [3]),
            ("BepInExPack/README.md", [4]),
            ("manifest.json", [5]),
            ("icon.png", [6]));

        var content = BepInExLoaderArchive.Read(zip, "BepInExPack");

        Assert.Equal("BepInExPack", content.RootFolder);
        Assert.Equal(
            new[]
            {
                "BepInEx/config/BepInEx.cfg",
                "BepInEx/core/BepInEx.Preloader.dll",
                "doorstop_config.ini",
            },
            content.AllowedPaths);
        Assert.Equal(["doorstop_config.ini"], content.TopLevelFiles);
    }

    [Fact]
    public void DerivesTheWrapperWhenOmitted()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInExPack/BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("BepInExPack/winhttp.dll", [2]));

        var content = BepInExLoaderArchive.Read(zip);

        Assert.Equal("BepInExPack", content.RootFolder);
        Assert.Equal(new[] { "winhttp.dll" }, content.TopLevelFiles);
    }

    [Fact]
    public void RefusesAnEntryOutsideTheWrapper()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInExPack/BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("elsewhere/file.dll", [2]));

        var exception = Assert.Throws<InvalidDataException>(() =>
        {
            _ = BepInExLoaderArchive.Read(zip, "BepInExPack");
        });

        Assert.Contains("elsewhere/file.dll", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesAnArchiveWithoutThePreloader()
    {
        var zip = TestArchives.ZipBytes(
            ("Pack/winhttp.dll", [1]),
            ("Pack/BepInEx/core/Other.dll", [2]));

        var exception = Assert.Throws<InvalidDataException>(() =>
        {
            _ = BepInExLoaderArchive.Read(zip, "Pack");
        });

        Assert.Contains("Preloader", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesAnAmbiguousDerivedWrapper()
    {
        var zip = TestArchives.ZipBytes(
            ("One/BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("Two/winhttp.dll", [2]));

        var exception = Assert.Throws<InvalidDataException>(() =>
        {
            _ = BepInExLoaderArchive.Read(zip);
        });

        Assert.Contains("more than one wrapper", exception.Message, StringComparison.Ordinal);
    }
}
