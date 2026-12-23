using Re.Module.Thunderstore;
using System.IO.Compression;
using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.Module.Recipes;
using Re.Module.Sdk;
using Re.Platform.Local;

namespace Re.Module.Recipes.Tests;

public sealed class MelonLoaderTests
{
    [Fact]
    public void MapsAThunderstorePackageIntoRecursiveProfileDirectories()
    {
        var zip = Zip(
            ("Mod.dll", "mod"),
            ("UserData/settings.cfg", "settings"),
            ("README.md", "docs"));

        var warnings = new List<string>();
        var files = MelonLoaderPackageMapper.Map(
            zip, "Author", "Mod", "recursive", warnings);

        files.Select(file => file.Path).Should().Equal(
            "Mods/Author-Mod/Mod.dll",
            "UserData/Author-Mod/settings.cfg");
        warnings.Should().BeEmpty();
        Action classic = () => MelonLoaderPackageMapper.Map(
            zip, "Author", "Mod", "classic", new List<string>());
        classic.Should().Throw<InvalidOperationException>().WithMessage("*install rules*");
    }

    [Fact]
    public void RefusesCaseOnlyMelonLoaderDestinationCollisions()
    {
        var zip = Zip(("Mod.dll", "one"), ("mod.dll", "two"));

        Action act = () => MelonLoaderPackageMapper.Map(
            zip, "Author", "Mod", "recursive", new List<string>());

        act.Should().Throw<InvalidDataException>().WithMessage("*differs only by case*");
    }

    [Fact]
    public void TheEmbeddedMelonLoaderPackSelectsItsOwnLoaderAndProfile()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        var pack = catalog.Find("gorilla-tag");
        pack.Should().NotBeNull();
        using var http = new HttpClient();
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
            http,
            processes: null,
            allowEffects: true,
            stores: RecipeTestProviders.Stores());

        var layout = runtime.Layout(pack!, app: null);
        var loader = runtime.Loader(pack!, layout);
        loader.Options.AllowedRoots.Should().Equal("MelonLoader");
        loader.Options.PreloaderRelativePath.Should().Be(
            "MelonLoader/net6/MelonLoader.dll");
        loader.Inspect().Installed.Should().BeFalse();
        runtime.Profiles(pack!, layout, loader).Should()
            .BeOfType<ContentProfiles>();
        runtime.Inspect(pack!).Loader.Installed.Should().BeFalse();
    }

    [Fact]
    public async Task InstallsAndRemovesAnUnwrappedMelonLoaderArchive()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-melon-loader", Guid.NewGuid().ToString("n"));
        var game = Path.Combine(root, "game");
        try
        {
            Directory.CreateDirectory(game);
            var layout = new LoaderLayout(Path.Combine(root, "launcher"), game);
            var options = new LoaderOptions(
                "MelonLoader",
                string.Empty,
                ["version.dll"],
                [
                    "MelonLoader/net6/MelonLoader.dll",
                    "MelonLoader/net6/Support.dll",
                    "version.dll",
                ],
                ["MelonLoader"])
            {
                PreloaderRelativePath = "MelonLoader/net6/MelonLoader.dll",
            };
            var loader = new LoaderInstaller(layout, options);
            var zip = Zip(
                ("MelonLoader/net6/MelonLoader.dll", "loader"),
                ("MelonLoader/net6/Support.dll", "support"),
                ("version.dll", "proxy"),
                ("README.md", "docs"));

            var installed = await loader.InstallAsync(zip, "0.7.3", force: false, default);

            installed.State.Installed.Should().BeTrue();
            installed.State.FileCount.Should().Be(3);
            File.Exists(Path.Combine(game, "version.dll")).Should().BeTrue();
            File.Exists(Path.Combine(game, "MelonLoader/net6/MelonLoader.dll"))
                .Should().BeTrue();

            var removed = await loader.RemoveAsync(default);

            removed.Deleted.Should().Be(3);
            loader.Inspect().Installed.Should().BeFalse();
            File.Exists(Path.Combine(game, "MelonLoader/net6/MelonLoader.dll"))
                .Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CreatesAProfileAndLinksItsContentIntoTheGame()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-melon-profiles", Guid.NewGuid().ToString("n"));
        var game = Path.Combine(root, "game");
        var launcher = Path.Combine(root, "launcher");
        try
        {
            Directory.CreateDirectory(game);
            var layout = new LoaderLayout(launcher, game);
            var profiles = new ContentProfiles(
                layout,
                new ContentProfileOptions
                {
                    ContentRoot = string.Empty,
                    ContentDirectories = ["Mods", "UserData"],
                },
                new DirectProfileWriter(layout));

            profiles.EnsureDefaultActive().Should().Be("default");
            Directory.Exists(Path.Combine(layout.ProfileRoot("default"), "Mods"))
                .Should().BeTrue();
            Directory.Exists(Path.Combine(layout.ProfileRoot("default"), "UserData"))
                .Should().BeTrue();
            profiles.List().Should().ContainSingle()
                .Which.Should().Match<ProfileSummary>(summary =>
                    summary.Name == "default" && summary.Active);

            var result = profiles.Activate("default", adopt: false);

            result.Profile.Active.Should().BeTrue();
            new DirectoryInfo(Path.Combine(game, "Mods")).LinkTarget.Should().NotBeNull();
            new DirectoryInfo(Path.Combine(game, "UserData")).LinkTarget.Should().NotBeNull();
        }
        finally
        {
            var linker = new ProfileLinker();
            foreach (var content in new[] { "Mods", "UserData" })
            {
                var link = Path.Combine(game, content);
                if (linker.IsLink(link))
                    linker.RemoveLink(game, link);
            }
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return stream.ToArray();
    }
}
