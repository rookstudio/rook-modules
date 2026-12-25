using Re.Abi;
using Re.Application.Launching;
using Re.Kernel.Contracts;
using Re.Module.Sdk;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library;

/// <summary>The unified library surface: one read model over every platform game contribution,
/// the user-owned overlay and launch routing. It stores no recipe and starts no process; a local
/// recipe is contributed by <c>library.local</c> and launched through the shared workflow.</summary>
public sealed class LibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Browse, organize and play the unified game library", 35),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var overlay = new LibraryOverlayRepository(store);
        var registry = builder.Services.Find<IGameStatusRegistry>();
        var playStats = builder.Services.Find<IPlayStats>();
        var paths = builder.Services.Find<ProductPaths>();
        var readModelPublisher = paths is null
            ? null
            : CreateReadModelPublisher(paths, builder.Services.Find<ISettingsService>());
        var externalArtwork = LibrarySteamArtwork.CreateResolver(
            builder.Services.Find<ModuleOptions>());
        var catalog = new LibraryCatalog(
            registry, overlay, playStats, store, readModelPublisher, externalArtwork);
        var collections = new LibraryCollectionsService(
            catalog, overlay, new LibraryCollectionRepository(store));
        var surfaceRegistry = builder.Services.Find<IModuleSurfaceRegistry>();
        if (surfaceRegistry is not null)
        {
            surfaceRegistry.Register(new LibrarySurfaceProvider(
                catalog, overlay, collections));
        }
        var launchWorkflow = builder.Services.Find<ILaunchWorkflow>();
        var managedProcesses = builder.Services.Find<IManagedProcessHost>();
        builder.AddPlugin(
            LibraryProductPlugin.Id,
            new LibraryProductPlugin(new LibraryOperations(
                catalog, overlay, launchWorkflow, playStats, managedProcesses, collections,
                builder.Services.Find<IGameTargetRegistry>(), registry)));
    }

    private static LibraryReadModelPublisher CreateReadModelPublisher(
        ProductPaths paths,
        ISettingsService? settings) =>
        new(
            LibraryReadModelStore.ForDataRoot(paths.Data),
            LibraryReadModelPublisher.ActiveLibraryOrigin,
            LibraryReadModelStore.ScopeFor(paths.ProfileRoot, paths.PortableRoot),
            ReadModelValidationContext.Current(null, ResolveTrustMode(settings)));

    private static string ResolveTrustMode(ISettingsService? settings)
    {
        if (settings is not null)
        {
            try
            {
                var view = settings.GetAsync(ProductSettingKeys.TrustMode, CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(view.Value))
                    return NormalizeTrustMode(view.Value);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                and not OperationCanceledException)
            {
                // Fall back to the environment/default below; the read model is best effort.
            }
        }
        var environment = Environment.GetEnvironmentVariable("RL_MODULE_TRUST_MODE");
        return string.IsNullOrWhiteSpace(environment)
            ? "Permissive"
            : NormalizeTrustMode(environment);
    }

    private static string NormalizeTrustMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "pinned" => "Pinned",
        "permissive" => "Permissive",
        // The host module trust policy treats an unknown configured mode as pinned.
        _ => "Pinned",
    };
}
