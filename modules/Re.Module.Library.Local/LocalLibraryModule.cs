using Re.Abi;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Local;

/// <summary>The local-recipe capability of the library. It owns recipe storage, profile
/// validation and the <see cref="ILibraryRecipeAuthority"/> that optional providers use; it
/// contributes its entries to the platform registry and exports the launchable subject the core
/// library routes. It does not reference the core library module or the optional compatibility,
/// import, install and metadata modules.</summary>
public sealed class LocalLibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library.local";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Manage and launch local games", 35),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var compatibility = new ExtensionPointSlot<ICompatibilityRuntime>();
        var repository = new LibraryRecipeStore(store, compatibility);
        var overlay = new LibraryOverlayRepository(store);
        builder.Services.Provide<ILibraryRecipeAuthority>(repository);
        var playStats = builder.Services.Find<IPlayStats>();

        var registry = builder.Services.Find<IGameStatusRegistry>();
        if (registry is not null)
        {
            registry.AddProvider(new LibraryGameStatusProvider(repository));
        }
        else
        {
            foreach (var game in repository.ListAsync().GetAwaiter().GetResult())
                builder.AddGame(
                    new LibraryGameStatus(repository, game.Id, game.Name),
                    LocalLibraryPlugin.Id);
        }

        var surfaceRegistry = builder.Services.Find<IModuleSurfaceRegistry>();
        if (surfaceRegistry is not null)
            surfaceRegistry.Register(new LocalLibrarySurfaceProvider(repository));

        builder.AddPlugin(
            LocalLibraryPlugin.Id,
            new LocalLibraryPlugin(repository, overlay, playStats, compatibility));
        builder.AddDoctorProbe(new LibraryDoctorProbe(repository));
    }
}
