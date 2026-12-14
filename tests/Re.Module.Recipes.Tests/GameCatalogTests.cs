using FluentAssertions;
using Re.Contracts.Commands;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.Module.Thunderstore;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

public sealed class GameCatalogTests
{
    [Fact]
    public void EmbeddedCatalogCacheRoundTripsTheSignedPacks()
    {
        var cache = Path.Combine(Path.GetTempPath(), "recipes-packs-" + Guid.NewGuid().ToString("n"));
        try
        {
            var first = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);
            Directory.GetFiles(cache, "packs-*.json").Should().HaveCount(2,
                "the full pack body and the compact registration view are separate cache files");

            var second = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);

            second.IsTrusted.Should().BeTrue();
            second.Errors.Should().BeEmpty();
            second.Packs.Select(pack => pack.Id)
                .Should().Equal(first.Packs.Select(pack => pack.Id));
            second.Packs.Select(pack => pack.AdmissionDigest)
                .Should().Equal(first.Packs.Select(pack => pack.AdmissionDigest));
        }
        finally
        {
            if (Directory.Exists(cache))
                Directory.Delete(cache, recursive: true);
        }
    }

    [Fact]
    public void TheEmbeddedCatalogCoversEveryGameAndAgreesWithEveryPack()
    {
        var catalog = ThunderstorePackageSourceProvider.LoadEmbeddedCatalog();
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Packs;

        catalog.Errors.Should().BeEmpty();
        catalog.Games.Should().HaveCountGreaterThanOrEqualTo(400);
        catalog.Games.Select(game => game.Id).Should().BeInAscendingOrder(StringComparer.Ordinal);
        var byId = catalog.Games.ToDictionary(game => game.Id, StringComparer.Ordinal);
        foreach (var pack in packs)
        {
            byId.Should().ContainKey(pack.Id);
            var game = byId[pack.Id];
            game.Support.Should().BeOneOf(
                PackageCatalogGame.SupportPack,
                PackageCatalogGame.SupportCurated);
            game.PackId.Should().Be(pack.Id);
            game.SteamAppId.Should().Be(pack.Game.Stores[0].AppId);
        }
        foreach (var game in catalog.Games.Where(game =>
                     game.Support is PackageCatalogGame.SupportPack
                         or PackageCatalogGame.SupportCurated))
        {
            packs.Should().Contain(pack => pack.Id == game.Id);
        }

        byId["valheim"].Support.Should().Be(PackageCatalogGame.SupportCurated);
        byId["riskofrain2"].Support.Should().Be(PackageCatalogGame.SupportPack);
        byId["hytale"].Reason.Should().Be(PackageCatalogGame.ReasonCompiledModule);
        byId.Values
            .Where(game => game.Support == PackageCatalogGame.SupportCatalog)
            .Should().OnlyContain(game => game.Reason != null);
    }

    [Fact]
    public void EveryEmbeddedPackOwnsItsOwnStorageKey()
    {
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary).Packs;

        packs.Should().OnlyContain(pack => pack.Game.StorageKey == pack.Id);
        packs.Select(pack => pack.Game.StorageKey).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void EveryEmbeddedPackBuildsTheLoaderOptionsItDeclares()
    {
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            packs,
            RecipeTestProviders.Vocabulary,
            new HttpClient(),
            processes: null,
            allowEffects: false);

        foreach (var pack in packs.Packs)
        {
            RecipeTestProviders.Vocabulary.IsEffectfulSupported(pack).Should().BeTrue(
                $"{pack.Id} must be admitted by the effectful family gate");
            var layout = new LoaderLayout(Path.Combine("data", pack.Id), GameDirectory: null);
            var loader = runtime.Loader(pack, layout);
            loader.Should().NotBeNull();
            runtime.Profiles(pack, layout, loader).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task TheCatalogCommandFiltersByQueryAndSupport()
    {
        var source = Source(ThunderstorePackageSourceProvider.LoadEmbeddedCatalog());

        var all = await source.ExecuteAsync(Invocation(new Dictionary<string, object?>()));
        var view = all.Should().BeOfType<RecipeCatalogView>().Subject;
        view.Games.Should().HaveCountGreaterThanOrEqualTo(400);
        view.Errors.Should().BeEmpty();

        var filtered = await source.ExecuteAsync(Invocation(new Dictionary<string, object?>
        {
            ["query"] = "valheim",
            ["support"] = "curated",
        }));
        var one = filtered.Should().BeOfType<RecipeCatalogView>().Subject;
        one.Games.Should().ContainSingle(game => game.Id == "valheim");
    }

    [Fact]
    public async Task TheCatalogCommandReportsCatalogDiagnostics()
    {
        var source = Source(PackageGameCatalog.Empty("catalog resource missing"));

        var result = await source.ExecuteAsync(Invocation(new Dictionary<string, object?>()));

        var view = result.Should().BeOfType<RecipeCatalogView>().Subject;
        view.Games.Should().BeEmpty();
        view.Errors.Should().Equal("catalog resource missing");
    }

    [Fact]
    public async Task RegistrationAdapterResolvesPackBodiesByPackId()
    {
        using var root = new RecipeCapabilitiesTests.TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var registration = runtime.Registrations.Single(entry => entry.Id == "repo");
        var share = new RecipeShareGame(runtime, registration);
        Directory.CreateDirectory(runtime.LayoutRoot(registration.StorageKey));

        share.GameId.Should().Be("eco:repo");
        (await share.ListTargetsAsync()).Should().BeEmpty();
    }

    private static RecipeCommandSource Source(PackageGameCatalog catalog)
    {
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            packs,
            RecipeTestProviders.WithCatalog(catalog),
            new HttpClient(),
            processes: null,
            allowEffects: false,
            gameCatalog: catalog);
        return new RecipeCommandSource(runtime);
    }

    private static DynamicCommandInvocation Invocation(
        IReadOnlyDictionary<string, object?> values) =>
        new("recipe/recipe.catalog", values, [], false);
}
