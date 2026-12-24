using Re.Contracts.Commands;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.Module.Sdk;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Recipes;

/// <summary>A game-neutral extension that loads official, signed game packs and contributes their
/// cards and commands. A pack selects fixed compiled primitives; this module names no game.</summary>
public sealed class RecipesModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "recipes";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("recipe", "Data-driven game packs", 30),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        PayloadMetadata.Register(RecipesJsonContext.Default);
        var services = builder.Services;
        var paths = services.Require<ProductPaths>();
        var options = services.Require<ModuleOptions>();
        var http = services.Require<HttpClient>();
        var processes = services.Find<IProcessQuery>();
        var vocabulary = new PackVocabulary(
            services.Find<LoaderFamilyRegistry>() ?? new LoaderFamilyRegistry(),
            services.Find<PackageSourceRegistry>() ?? new PackageSourceRegistry());
        var embedded = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            vocabulary,
            PackCatalog.LegacyCacheDirectory(paths));
        var admission = services.Find<IPackAdmission>();
        var external = PackCatalog.LoadExternal(
            PackFeedLayout.ActiveDirectory(paths.Data),
            admission,
            vocabulary);
        var catalog = PackCatalog.Combine(embedded, external);
        var allowEffects = catalog.Registrations.Any(pack => pack.Trusted)
            && vocabulary.ProviderErrors().Count == 0
            && !string.Equals(
                options.Setting("RL_RECIPE_EFFECTS"), "0", StringComparison.Ordinal);
        var registry = services.Find<IGameStatusRegistry>();
        var stores = services.Find<StoreIntegrationRegistry>() ?? new StoreIntegrationRegistry();
        var runtime = new RecipeRuntime(
            paths,
            options,
            catalog,
            vocabulary,
            http,
            processes,
            allowEffects,
            admission,
            registry,
            stores: stores);

        var launchGate = services.Find<IGameLaunchGate>();
        var launch = new RecipeInstallLaunch(runtime, launchGate);
        builder.AddPlugin(RecipeLaunchPlugin.Id, new RecipeLaunchPlugin(runtime, launch));
        var source = new RecipeCommandSource(
            runtime,
            launchGate: launchGate);
        if (services.Find<DynamicCommandSourceRegistry>() is { } sources)
            sources.Add(source);
        else
            services.Provide<IDynamicCommandSource>(source);
        builder.AddDoctorProbe(new RecipeDoctorProbe(runtime));
        foreach (var pack in runtime.Registrations)
            builder.AddShareGame(new RecipeShareGame(runtime, pack));
        if (registry is not null)
            registry.AddProvider(new RecipeGameStatusProvider(runtime));
    }
}
