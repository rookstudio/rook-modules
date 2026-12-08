using FluentAssertions;
using Re.Contracts.Commands;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

public sealed class GameCatalogTests
{
    [Fact]
    public void TheEmbeddedCatalogCoversEveryGameAndAgreesWithEveryPack()
    {
        var catalog = CatalogLoader.LoadEmbedded(typeof(RecipesModule).Assembly);
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly).Packs;

        catalog.Errors.Should().BeEmpty();
        catalog.Games.Should().HaveCountGreaterThanOrEqualTo(400);
        catalog.Games.Select(game => game.Id).Should().BeInAscendingOrder(StringComparer.Ordinal);
        var byId = catalog.Games.ToDictionary(game => game.Id, StringComparer.Ordinal);
        foreach (var pack in packs)
        {
            byId.Should().ContainKey(pack.Id);
            var game = byId[pack.Id];
            game.Support.Should().BeOneOf(
                ThunderstoreCatalogGame.SupportPack,
                ThunderstoreCatalogGame.SupportCurated);
            game.PackId.Should().Be(pack.Id);
            game.SteamAppId.Should().Be(pack.Game.Stores[0].AppId);
        }
        foreach (var game in catalog.Games.Where(game =>
                     game.Support is ThunderstoreCatalogGame.SupportPack
                         or ThunderstoreCatalogGame.SupportCurated))
        {
            packs.Should().Contain(pack => pack.Id == game.Id);
        }

        byId["valheim"].Support.Should().Be(ThunderstoreCatalogGame.SupportCurated);
        byId["riskofrain2"].Support.Should().Be(ThunderstoreCatalogGame.SupportPack);
        byId["hytale"].Reason.Should().Be(ThunderstoreCatalogGame.ReasonCompiledModule);
        byId.Values
            .Where(game => game.Support == ThunderstoreCatalogGame.SupportCatalog)
            .Should().OnlyContain(game => game.Reason != null);
    }

    [Fact]
    public void EveryEmbeddedPackOwnsItsOwnStorageKey()
    {
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly).Packs;

        packs.Should().OnlyContain(pack => pack.Game.StorageKey == pack.Id);
        packs.Select(pack => pack.Game.StorageKey).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void EveryEmbeddedPackBuildsTheLoaderOptionsItDeclares()
    {
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly);
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            packs,
            CatalogLoader.LoadEmbedded(typeof(RecipesModule).Assembly),
            new HttpClient(),
            processes: null,
            allowEffects: false);

        foreach (var pack in packs.Packs)
        {
            pack.IsEffectfulSupported.Should().BeTrue(
                $"{pack.Id} must be admitted by the effectful family gate");
            var layout = new LoaderLayout(Path.Combine("data", pack.Id), GameDirectory: null);
            runtime.Loader(pack, layout).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task TheCatalogCommandFiltersByQueryAndSupport()
    {
        var source = Source(CatalogLoader.LoadEmbedded(typeof(RecipesModule).Assembly));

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
        var source = Source(ThunderstoreCatalog.Empty("catalog resource missing"));

        var result = await source.ExecuteAsync(Invocation(new Dictionary<string, object?>()));

        var view = result.Should().BeOfType<RecipeCatalogView>().Subject;
        view.Games.Should().BeEmpty();
        view.Errors.Should().Equal("catalog resource missing");
    }

    private static RecipeCommandSource Source(ThunderstoreCatalog catalog)
    {
        var packs = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly);
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            packs,
            catalog,
            new HttpClient(),
            processes: null,
            allowEffects: false);
        return new RecipeCommandSource(runtime);
    }

    private static DynamicCommandInvocation Invocation(
        IReadOnlyDictionary<string, object?> values) =>
        new("recipe/recipe.catalog", values, [], false);
}
