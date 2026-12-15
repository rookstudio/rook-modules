using Re.Module.Thunderstore;
using System.Text.Json;
using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.GameKit;
using Re.Module.Sdk;
using Re.Platform.Local;

namespace Re.Module.Recipes.Tests;

/// <summary>The migration contract: the documents the old compiled Valheim/R.E.P.O. modules wrote
/// (loader.json, profiles/&lt;name&gt;/profile.json, active-profile) are read by the pack runtime at
/// the same data key and profile paths. A fixture from that shape is the parity evidence, not a
/// claim in prose.</summary>
public sealed class MigrationParityTests
{
    [Theory]
    [InlineData("valheim")]
    [InlineData("repo")]
    public void OldLoaderAndProfileDocumentsRemainReadable(string packId)
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipe-parity", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var game = Path.Combine(root, "game");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(game);
        try
        {
            var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
            var pack = catalog.Find(packId)!;
            var runtime = new RecipeRuntime(
                new ProductPaths(data, Path.Combine(root, "config"), Path.Combine(root, "cache")),
                new ModuleOptions(false, null, new Dictionary<string, string>()),
                catalog,
                RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
                new HttpClient(),
                processes: null,
                allowEffects: false,
                stores: RecipeTestProviders.Stores());
            var layout = new LoaderLayout(Path.Combine(data, packId), game);

            // The old module wrote these files and this manifest; the runtime must read them
            // without a migration step.
            var loaderFiles = new List<LoaderFile>();
            foreach (var relative in pack.Loader.AllowedPaths)
            {
                var path = Path.Combine(game, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var bytes = System.Text.Encoding.UTF8.GetBytes("fixture:" + relative);
                File.WriteAllBytes(path, bytes);
                loaderFiles.Add(new LoaderFile(relative, AtomicFile.Sha256(bytes)));
            }
            Directory.CreateDirectory(layout.LauncherRoot);
            File.WriteAllText(
                layout.LoaderFile,
                JsonSerializer.Serialize(
                    new LoaderManifest(loaderFiles) { Version = pack.Loader.Package.Version },
                    SafeFiles.JsonOptions));

            var profileRoot = layout.ProfileRoot("default");
            Directory.CreateDirectory(Path.Combine(profileRoot, "plugins"));
            var pluginBytes = new byte[] { 0x4d, 0x5a, 0x90 };
            File.WriteAllBytes(Path.Combine(profileRoot, "plugins", "Fixture.dll"), pluginBytes);
            var document = new ProfileDocument(
            [
                new InstalledPackage(
                    "Author",
                    "Fixture",
                    "1.0.0",
                    [],
                    true,
                    [new ManagedFile("plugins/Fixture.dll", AtomicFile.Sha256(pluginBytes))]),
            ])
            {
                Name = "default",
            };
            File.WriteAllText(
                layout.ProfileFile("default"),
                JsonSerializer.Serialize(document, SafeFiles.JsonOptions));
            File.WriteAllText(layout.ActiveProfileFile, "default" + Environment.NewLine);

            var loader = runtime.Loader(pack, layout);
            var state = loader.Inspect();
            var profiles = runtime.Profiles(pack, layout, loader);
            var listed = profiles.List();
            var read = profiles.Read("default");

            state.Installed.Should().BeTrue(state.Detail);
            state.Version.Should().Be(pack.Loader.Package.Version);
            profiles.ActiveName.Should().Be("default");
            listed.Should().ContainSingle(profile => profile.Name == "default" && profile.Enabled == 1);
            read.Packages.Should().ContainSingle(package => package.Key == "Author/Fixture");
            layout.LauncherRoot.Should().Be(Path.Combine(data, packId));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
