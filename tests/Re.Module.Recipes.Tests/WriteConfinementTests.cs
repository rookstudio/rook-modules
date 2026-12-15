using Re.Module.Thunderstore;
using FluentAssertions;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

/// <summary>Pack art and profile exports go through the confined set, so a swapped link is
/// replaced or refused instead of writing outside the cache or the named destination.</summary>
public sealed class WriteConfinementTests
{
    [Fact]
    public void Art_WritesTheDigestNamedFileAndRepairsIt()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = Runtime(root.Path, http);
        var pack = runtime.Packs.First(candidate => candidate.Art is not null);
        var expected = Convert.FromBase64String(pack.Art!.Data);

        var image = runtime.Art(pack);

        image.Should().NotBeNull();
        var source = image!.Source;
        File.ReadAllBytes(source).Should().Equal(expected);
        File.WriteAllBytes(source, [0, 1, 2]);
        runtime.Art(pack)!.Source.Should().Be(source);
        File.ReadAllBytes(source).Should().Equal(expected);
    }

    [Fact]
    public void Art_ReplacesAFileSymlinkWithoutTouchingItsTarget()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = Runtime(root.Path, http);
        var pack = runtime.Packs.First(candidate => candidate.Art is not null);
        var art = pack.Art!;
        var directory = Path.Combine(root.Path, "cache", "rook", "pack-art");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, $"{pack.Id}-{art.Sha256}.png");
        var outside = Path.Combine(root.Path, "outside.png");
        var signed = Convert.FromBase64String(art.Data);
        File.WriteAllBytes(outside, signed);
        File.CreateSymbolicLink(target, outside);

        var image = runtime.Art(pack);

        image.Should().NotBeNull();
        File.ReadAllBytes(outside).Should().Equal(signed);
        File.ReadAllBytes(target).Should().Equal(signed);
        new FileInfo(target).LinkTarget.Should().BeNull();
    }

    [Fact]
    public void Art_RefusesALinkedCacheDirectoryAndWritesNothingOutside()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = Runtime(root.Path, http);
        var pack = runtime.Packs.First(candidate => candidate.Art is not null);
        Directory.CreateDirectory(Path.Combine(root.Path, "cache", "rook"));
        var outside = Path.Combine(root.Path, "outside-art");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(
            Path.Combine(root.Path, "cache", "rook", "pack-art"), outside);

        runtime.Art(pack).Should().BeNull();
        Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
    }

    [Fact]
    public async Task ProfilesExport_CreatesTheNamedDirectoryAndWritesThere()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = Runtime(root.Path, http);
        var pack = runtime.Packs.First(candidate => candidate.Id == "repo");
        runtime.InspectContext(pack).Profiles.Create("exported");
        var destination = Path.Combine(root.Path, "nested", "export", "profile.json");
        var source = new RecipeCommandSource(runtime);

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.profiles.export",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["name"] = "exported",
                ["file"] = destination,
                ["allow-write"] = true,
            },
            [],
            false));

        result.Should().BeAssignableTo<ICommandOutcome>().Which.Succeeded.Should().BeTrue();
        File.Exists(destination).Should().BeTrue();
    }

    [Fact]
    public async Task ProfilesExport_ReplacesAFileSymlinkWithoutTouchingItsTarget()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = Runtime(root.Path, http);
        var pack = runtime.Packs.First(candidate => candidate.Id == "repo");
        runtime.InspectContext(pack).Profiles.Create("exported");
        var directory = Path.Combine(root.Path, "export-link");
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, "profile.json");
        var outside = Path.Combine(root.Path, "outside-export.json");
        File.WriteAllText(outside, "sentinel");
        File.CreateSymbolicLink(destination, outside);
        var source = new RecipeCommandSource(runtime);

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.profiles.export",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["name"] = "exported",
                ["file"] = destination,
                ["allow-write"] = true,
            },
            [],
            false));

        result.Should().BeAssignableTo<ICommandOutcome>().Which.Succeeded.Should().BeTrue();
        File.ReadAllText(outside).Should().Be("sentinel");
        new FileInfo(destination).LinkTarget.Should().BeNull();
        File.ReadAllText(destination).Should().Contain("exported");
    }

    private static RecipeRuntime Runtime(string root, HttpClient http)
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        return new RecipeRuntime(
            new ProductPaths(
                Path.Combine(root, "data"),
                Path.Combine(root, "config"),
                Path.Combine(root, "cache")),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
            http,
            processes: null,
            allowEffects: catalog.IsTrusted,
            stores: RecipeTestProviders.Stores());
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-write-confinement-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
