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
    public void EmbeddedCatalogLoadsSignedPacksWithoutAPersistedCache()
    {
        var cache = TempCacheDirectory();
        try
        {
            var first = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);
            Directory.Exists(cache).Should().BeFalse(
                "signed embedded resources are the only catalog source");

            var second = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);

            second.IsTrusted.Should().BeTrue();
            second.Errors.Should().BeEmpty();
            second.Packs.Select(pack => pack.Id)
                .Should().Equal(first.Packs.Select(pack => pack.Id));
            second.Packs.Select(pack => pack.AdmissionDigest)
                .Should().Equal(first.Packs.Select(pack => pack.AdmissionDigest));
            second.Packs.Should().OnlyContain(pack => pack.Trusted);
        }
        finally
        {
            DeleteCache(cache);
        }
    }

    [Fact]
    public void TamperedCacheBodyIsIgnoredAndRemoved()
    {
        var cache = TempCacheDirectory();
        try
        {
            var first = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);
            var baseline = first.Find("repo")!;
            Directory.CreateDirectory(cache);
            var mvid = typeof(RecipesModule).Assembly.ManifestModule.ModuleVersionId.ToString("n");
            var cacheFile = Path.Combine(cache, "packs-" + mvid + ".json");
            File.WriteAllText(cacheFile, $$"""
                {
                  "schema": 2,
                  "mvid": "{{mvid}}",
                  "documents": [
                    {
                      "name": "Re.Module.Recipes.packs.repo.json",
                      "content": "{\"id\":\"repo\",\"displayName\":\"Tampered\"}"
                    }
                  ]
                }
                """);

            var reloaded = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);

            reloaded.IsTrusted.Should().BeTrue();
            reloaded.Errors.Should().BeEmpty();
            var repo = reloaded.Find("repo")!;
            repo.DisplayName.Should().Be(baseline.DisplayName);
            repo.AdmissionDigest.Should().Be(baseline.AdmissionDigest);
            File.Exists(cacheFile).Should().BeFalse(
                "persisted pack caches are never read and are discarded in place");
        }
        finally
        {
            DeleteCache(cache);
        }
    }

    [Fact]
    public void TamperedCacheCannotAddAnUnindexedPack()
    {
        var cache = TempCacheDirectory();
        try
        {
            Directory.CreateDirectory(cache);
            var mvid = typeof(RecipesModule).Assembly.ManifestModule.ModuleVersionId.ToString("n");
            var cacheFile = Path.Combine(cache, "packs-" + mvid + ".json");
            File.WriteAllText(cacheFile, $$"""
                {
                  "schema": 2,
                  "mvid": "{{mvid}}",
                  "documents": [
                    {
                      "name": "Re.Module.Recipes.packs.evil.json",
                      "content": "{\"id\":\"evil\",\"displayName\":\"Evil\",\"trusted\":true}"
                    }
                  ]
                }
                """);

            var reloaded = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);

            reloaded.IsTrusted.Should().BeTrue();
            reloaded.Errors.Should().BeEmpty();
            reloaded.Find("evil").Should().BeNull();
            reloaded.FindRegistration("evil").Should().BeNull();
            File.Exists(cacheFile).Should().BeFalse();
        }
        finally
        {
            DeleteCache(cache);
        }
    }

    [Fact]
    public void LegacyRegistrationCacheCannotGrantTrust()
    {
        var cache = TempCacheDirectory();
        try
        {
            Directory.CreateDirectory(cache);
            var mvid = typeof(RecipesModule).Assembly.ManifestModule.ModuleVersionId.ToString("n");
            var registrationFile = Path.Combine(cache, "packs-" + mvid + ".reg.json");
            File.WriteAllText(registrationFile, $$"""
                {
                  "schema": 1,
                  "mvid": "{{mvid}}",
                  "isTrusted": true,
                  "errors": [],
                  "packs": [
                    {
                      "id": "evil",
                      "version": "9.9.9",
                      "displayName": "Evil",
                      "ecosystemId": "steam",
                      "family": "bepinex-thunderstore/v1",
                      "sourceKind": "thunderstore",
                      "sourceCommunity": "evil",
                      "storageKey": "evil",
                      "steamAppId": 1,
                      "trusted": true,
                      "admissionDigest": "{{new string('a', 64)}}",
                      "external": false
                    }
                  ]
                }
                """);

            var catalog = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);

            catalog.IsTrusted.Should().BeTrue();
            catalog.Errors.Should().BeEmpty();
            catalog.FindRegistration("evil").Should().BeNull();
            catalog.Packs.Should().NotContain(pack => pack.Id == "evil");
            File.Exists(registrationFile).Should().BeFalse(
                "obsolete trust-carrying cache files are discarded");
            Directory.EnumerateFiles(cache).Should().BeEmpty();
        }
        finally
        {
            DeleteCache(cache);
        }
    }

    [Fact]
    public void LegacyFullCacheCannotGrantTrust()
    {
        var cache = TempCacheDirectory();
        try
        {
            Directory.CreateDirectory(cache);
            var mvid = typeof(RecipesModule).Assembly.ManifestModule.ModuleVersionId.ToString("n");
            var cacheFile = Path.Combine(cache, "packs-" + mvid + ".json");
            File.WriteAllText(cacheFile, $$"""
                {
                  "schema": 1,
                  "mvid": "{{mvid}}",
                  "isTrusted": true,
                  "errors": [],
                  "packs": []
                }
                """);

            var catalog = PackCatalog.LoadEmbedded(
                typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary, cache);

            catalog.IsTrusted.Should().BeTrue();
            catalog.Errors.Should().BeEmpty();
            catalog.Find("repo").Should().NotBeNull();
            File.Exists(cacheFile).Should().BeFalse(
                "the persisted pack cache is no longer read or written");
        }
        finally
        {
            DeleteCache(cache);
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
            game.Stores.Should().Contain(
                RecipeTestProviders.SteamKind,
                pack.Game.Stores[0].AppId.Value);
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
            allowEffects: false,
            stores: RecipeTestProviders.Stores());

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

    private static string TempCacheDirectory() =>
        Path.Combine(Path.GetTempPath(), "recipes-packs-" + Guid.NewGuid().ToString("n"));

    private static void DeleteCache(string cache)
    {
        if (Directory.Exists(cache))
            Directory.Delete(cache, recursive: true);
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
            gameCatalog: catalog,
            stores: RecipeTestProviders.Stores());
        return new RecipeCommandSource(runtime);
    }

    private static DynamicCommandInvocation Invocation(
        IReadOnlyDictionary<string, object?> values) =>
        new("recipe/recipe.catalog", values, [], false);
}
