using Re.Abi;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library.Local;

/// <summary>The local-recipe capability of the library. It owns recipe storage, profile
/// validation, imports, the recipe installer and the compatibility surface; it contributes its
/// entries to the platform registry and exports the launchable subject the core library routes.
/// It does not reference the core library module.</summary>
public sealed class LocalLibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library.local";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Manage, import and launch local games", 35),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var repository = new LibraryRepository(store);
        var managedRunners = new ManagedRunnerRepository(store);
        var managedComponents = new ManagedComponentRepository(store);
        var installRecords = new LibraryInstallRepository(store);
        var options = builder.Services.Require<ModuleOptions>();
        var installer = new LibraryInstaller(repository, installRecords, options);
        var artworkCache = new LibraryArtworkCache(options);
        var playStats = builder.Services.Find<IPlayStats>();
        var http = builder.Services.Find<HttpClient>();

        var registry = builder.Services.Find<IGameStatusRegistry>();
        if (registry is not null)
        {
            registry.AddProvider(new LibraryGameStatusProvider(repository));
        }
        else
        {
            foreach (var game in repository.ListAsync().GetAwaiter().GetResult())
                builder.AddGame(new LibraryGameStatus(repository, game.Id, game.Name));
        }

        var launchable = new LocalRecipeLaunch(repository);
        var storage = new LocalRecipeStorage(repository);
        builder.AddPlugin(
            LocalLibraryPlugin.Id,
            new LocalLibraryPlugin(
                new LibraryOperations(
                    repository, managedRunners, managedComponents, installer, options,
                    artworkCache, playStats, http),
                launchable,
                storage));
        builder.AddDoctorProbe(new LibraryDoctorProbe(repository, options));
    }
}
