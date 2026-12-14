namespace Re.GameFamilies.Loaders.Tests;

public sealed class LoaderArchiveTests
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

        var content = LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll", "BepInExPack");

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

        var content = LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll");

        Assert.Equal("BepInExPack", content.RootFolder);
        Assert.Equal(new[] { "winhttp.dll" }, content.TopLevelFiles);
    }

    [Fact]
    public void RefusesA_case_only_collision()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInExPack/BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("BepInExPack/BepInEx/core/bepinex.preloader.dll", [2]));

        var exception = Assert.Throws<InvalidDataException>(() =>
            LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll", "BepInExPack"));

        Assert.Contains("case-only", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesAnEntryOutsideTheWrapper()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInExPack/BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("elsewhere/file.dll", [2]));

        var exception = Assert.Throws<InvalidDataException>(() =>
        {
            _ = LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll", "BepInExPack");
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
            _ = LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll", "Pack");
        });

        Assert.Contains("Preloader", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SeveralTopLevelFoldersMeanAnUnwrappedPackage()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("Other/file.dll", [2]),
            ("winhttp.dll", [3]));

        var content = LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll");

        Assert.Equal(string.Empty, content.RootFolder);
        Assert.Contains("Other/file.dll", content.AllowedPaths);
    }
}

public sealed class LoaderInstallerGenerationTests
{
    [Fact]
    public void ReadsABepInEx6ArchiveAndNormalizesBackslashes()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInExPack\\BepInEx\\core\\BepInEx.Preloader.Core.dll", [1]),
            ("BepInExPack\\BepInEx\\core\\BepInEx.Core.dll", [2]),
            ("BepInExPack\\dotnet\\hostpolicy.dll", [3]),
            ("BepInExPack\\winhttp.dll", [4]),
            ("LICENSE", [5]));

        var content = LoaderArchive.Read(
            zip, "BepInEx/core/BepInEx.Preloader.Core.dll");

        Assert.Equal("BepInExPack", content.RootFolder);
        Assert.Equal(
            new[]
            {
                "BepInEx/core/BepInEx.Core.dll",
                "BepInEx/core/BepInEx.Preloader.Core.dll",
                "dotnet/hostpolicy.dll",
                "winhttp.dll",
            },
            content.AllowedPaths);
        Assert.Equal(new[] { "winhttp.dll" }, content.TopLevelFiles);
    }

    [Fact]
    public void DerivesAnUnwrappedLoaderPackage()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("doorstop_config.ini", [2]),
            ("winhttp.dll", [3]),
            ("README.md", [4]));

        var content = LoaderArchive.Read(zip, "BepInEx/core/BepInEx.Preloader.dll");

        Assert.Equal(string.Empty, content.RootFolder);
        Assert.Equal(
            new[]
            {
                "BepInEx/core/BepInEx.Preloader.dll",
                "doorstop_config.ini",
                "winhttp.dll",
            },
            content.AllowedPaths);
    }

    [Fact]
    public void ReadsAnUnwrappedPackageWhenTheWrapperIsExplicitlyEmpty()
    {
        var zip = TestArchives.ZipBytes(
            ("BepInEx/core/BepInEx.Preloader.dll", [1]),
            ("doorstop_config.ini", [2]));

        var content = LoaderArchive.Read(
            zip, "BepInEx/core/BepInEx.Preloader.dll", string.Empty);

        Assert.Equal(string.Empty, content.RootFolder);
        Assert.Contains("BepInEx/core/BepInEx.Preloader.dll", content.AllowedPaths);
    }

    [Fact]
    public void AcceptsAWrappedLoaderWithNoRootFiles()
    {
        var zip = TestArchives.ZipBytes(
            ("Northstar/NorthstarLauncher.exe", [1]),
            ("Northstar/R2Northstar/Northstar.dll", [2]));

        var content = LoaderArchive.Read(
            zip, "Northstar/R2Northstar/Northstar.dll", string.Empty);

        Assert.Equal(string.Empty, content.RootFolder);
        Assert.Empty(content.TopLevelFiles);
        Assert.Contains("Northstar/NorthstarLauncher.exe", content.AllowedPaths);
    }

    [Fact]
    public void RefusesAnEmptyPreloader()
    {
        var zip = TestArchives.ZipBytes(
            ("Pack/BepInEx/core/BepInEx.Preloader.dll", [1]));

        Assert.Throws<ArgumentException>(() =>
            LoaderArchive.Read(zip, string.Empty, "Pack"));
    }
}
