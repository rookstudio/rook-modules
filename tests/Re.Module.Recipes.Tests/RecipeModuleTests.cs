using FluentAssertions;
using Re.Contracts.Commands;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.Module.Loaders;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Module.Thunderstore;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;

namespace Re.Module.Recipes.Tests;

public sealed class RecipeModuleTests
{
    [Fact]
    public async Task ModuleContributesCardsAndDynamicCommands()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.SourcesWithEmbeddedCatalog);
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            host.Services.Find<DynamicCommandSourceRegistry>()!.Sources
                .Should().ContainSingle(source => source.Id == "recipes");
            var list = await host.RunAsync("recipe", "packs", "list");

            list.ExitCode.Should().Be(0, list.StandardError + list.StandardOutput);
            list.StandardOutput.Should().Contain("R.E.P.O.");
            list.StandardOutput.Should().Contain("repo");
            host.GameStatuses.Revision.Should().BeGreaterThan(0);
            (await host.GameStatuses.ListAsync()).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderModulesComposeThroughModuleServices()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            await using var host = await ModuleTestHost.StartAsync(
                new ILauncherModule[]
                {
                    new Re.Module.Loaders.LoadersModule(),
                    new Re.Module.Thunderstore.ThunderstoreModule(),
                    new RecipesModule(),
                },
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            var families = host.Services.Find<Re.GameFamilies.Loaders.LoaderFamilyRegistry>();
            families.Should().NotBeNull();
            families!.All.Select(family => family.Primitive)
                .Should().Contain(["bepinex5.loader", "bepinex6.loader", "melonloader.loader"]);
            families.Entries.Should().OnlyContain(entry =>
                entry.Owner == "loaders"
                && entry.Metadata.ContractVersion
                    == Re.GameFamilies.Loaders.LoaderFamilyRegistry.SupportedContractVersion);
            var sources = host.Services.Find<Re.GameFamilies.Content.PackageSourceRegistry>();
            sources.Should().NotBeNull();
            sources!.Descriptors.Should().ContainSingle(descriptor => descriptor.Kind == "thunderstore");
            sources.Entries.Should().OnlyContain(entry =>
                entry.Owner == "thunderstore"
                && entry.Metadata.ContractVersion
                    == Re.GameFamilies.Content.PackageSourceRegistry.SupportedContractVersion);
            var catalog = await host.RunAsync("recipe", "catalog", "valheim");
            catalog.ExitCode.Should().Be(0, catalog.StandardError + catalog.StandardOutput);
            catalog.StandardOutput.Should().Contain("Valheim");

            var validate = await host.RunAsync("recipe", "packs", "validate");
            validate.ExitCode.Should().Be(0, validate.StandardError + validate.StandardOutput);
            validate.StandardOutput.Should().Contain("valid");
            validate.StandardOutput.Should().NotContain("No loader-family provider");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WithdrawingAndRestoringProvidersKeepsCardsAndRestoresEffects()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            await using var host = await ModuleTestHost.StartAsync(
                new ILauncherModule[]
                {
                    new LoadersModule(),
                    new ThunderstoreModule(),
                    new RecipesModule(),
                },
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "1",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });
            var families = host.Services.Find<LoaderFamilyRegistry>()!;
            var sources = host.Services.Find<PackageSourceRegistry>()!;

            var before = await host.RunAsync("recipe", "packs", "validate");
            before.StandardOutput.Should().Contain("valid");
            before.StandardOutput.Should().NotContain("No loader-family provider");

            foreach (var family in families.All.ToArray())
                families.Remove(family.Primitive);
            sources.Remove("thunderstore");
            families.All.Should().BeEmpty();
            sources.Descriptors.Should().BeEmpty();

            var cards = await host.RunAsync("recipe", "packs", "list");
            cards.ExitCode.Should().Be(0, cards.StandardError + cards.StandardOutput);
            cards.StandardOutput.Should().Contain("R.E.P.O.");

            var withdrawn = await host.RunAsync("recipe", "packs", "validate");
            withdrawn.StandardOutput.Should().Contain("No loader-family provider is registered");
            withdrawn.StandardOutput.Should().Contain("No package-source provider is registered");

            var refused = await host.RunAsync(
                "recipe", "loader", "install", "repo", "--allow-network", "--allow-write");
            (refused.StandardOutput + refused.StandardError)
                .Should().Contain("source provider is registered");

            foreach (var provider in FirstPartyLoaderFamilies.Providers)
                families.Register(provider, "loaders");
            sources.Register(new ThunderstorePackageSourceProvider(), "thunderstore");

            var restored = await host.RunAsync("recipe", "packs", "validate");
            restored.StandardOutput.Should().Contain("valid");
            restored.StandardOutput.Should().NotContain("No loader-family provider");
            restored.StandardOutput.Should().NotContain("No package-source provider");
            families.All.Select(family => family.Primitive)
                .Should().Contain(["bepinex5.loader", "bepinex6.loader", "melonloader.loader"]);
            sources.Descriptors.Should().ContainSingle(descriptor => descriptor.Kind == "thunderstore");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MissingProviderModulesStayVisibleAsDiagnostics()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            var list = await host.RunAsync("recipe", "packs", "list");
            list.ExitCode.Should().Be(0, list.StandardError + list.StandardOutput);
            list.StandardOutput.Should().Contain("R.E.P.O.");

            var validate = await host.RunAsync("recipe", "packs", "validate");
            validate.ExitCode.Should().Be(0, validate.StandardError + validate.StandardOutput);
            validate.StandardOutput.Should().Contain("No loader-family provider is registered");
            validate.StandardOutput.Should().Contain("No package-source provider is registered");

            var status = await host.RunAsync("recipe", "status", "gorilla-tag");
            status.ExitCode.Should().Be(0, status.StandardError + status.StandardOutput);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CatalogCommandListsEveryGameWithSupport()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.SourcesWithEmbeddedCatalog);
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            var filtered = await host.RunAsync("recipe", "catalog", "valheim");
            filtered.ExitCode.Should().Be(0, filtered.StandardError + filtered.StandardOutput);
            filtered.StandardOutput.Should().Contain("Valheim");
            filtered.StandardOutput.Should().NotContain("Risk of Rain 2");

            var catalogOnly = await host.RunAsync(
                "recipe", "catalog", "--support", "catalog");
            catalogOnly.ExitCode.Should().Be(
                0, catalogOnly.StandardError + catalogOnly.StandardOutput);
            catalogOnly.StandardOutput.Should().Contain("Brotato");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EffectfulLoaderCommandRefusesWhenEffectsAreOptedOut()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.SourcesWithEmbeddedCatalog);
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            var result = await host.RunAsync(
                "recipe", "loader", "install", "repo", "--allow-network", "--allow-write");

            result.ExitCode.Should().Be(1, result.StandardError + result.StandardOutput);
            result.StandardOutput.Should().Contain("Effectful recipes are disabled");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProfileWritesAreRefusedWhenEffectsAreOptedOut()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.SourcesWithEmbeddedCatalog);
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            var result = await host.RunAsync(
                "recipe", "profiles", "create", "repo", "default", "--yes");

            result.ExitCode.Should().Be(1, result.StandardError + result.StandardOutput);
            result.StandardOutput.Should().Contain("Effectful recipes are disabled");
            Directory.Exists(Path.Combine(data, "repo", "profiles", "default"))
                .Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ValheimIsEffectfulAndCanCreateAProfileByDefault()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-module-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.SourcesWithEmbeddedCatalog);
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            var result = await host.RunAsync(
                "recipe", "profiles", "create", "valheim", "default", "--yes");

            result.ExitCode.Should().Be(0, result.StandardError + result.StandardOutput);
            Directory.Exists(Path.Combine(data, "rook", "valheim", "profiles", "default"))
                .Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConformanceAcceptsDynamicRecipeCardsAndSharePayloadContracts()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-conformance-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new ModuleOptions(
                false,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RL_RECIPE_EFFECTS"] = "0",
                }).WithSettings(["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"]));
            services.Provide(new HttpClient());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.Sources);
            var registry = new RecordingGameStatusRegistry();
            services.Provide<IGameStatusRegistry>(registry);

            var report = ModuleConformance.Inspect(
                new RecipesModule(), services, ModuleKind.Extension);

            report.IsValid.Should().BeTrue(
                string.Join("; ", report.Issues.Select(issue => issue.Message)));
            report.ContentSortProviders.Should().BeEmpty(
                "recipes cards are dynamic and never registered with AddGame");
            report.ShareGames.Should().NotBeEmpty();
            registry.ProviderCount.Should().Be(1);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingGameStatusRegistry : IGameStatusRegistry
    {
        public int ProviderCount { get; private set; }

        public long Revision { get; private set; }

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public void Add(IGameStatus game) => Revision++;

        public void AddProvider(IGameStatusProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ProviderCount++;
            Revision++;
        }

        public bool Remove(string gameId) => false;

        public bool RemoveProvider(IGameStatusProvider provider) => false;

        public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IGameStatus>>([]);
    }
}
