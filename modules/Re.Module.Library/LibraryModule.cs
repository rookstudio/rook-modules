using Re.Abi;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library;

/// <summary>A local, store-neutral game library: catalogue metadata and named launch profiles for
/// native games, Wine prefixes, emulator frontends and wrapper commands. It is an extension
/// module, not a game ecosystem, so a game entry names its own runner and the base launcher stays
/// game-free.</summary>
public sealed class LibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library";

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
        var sessions = new LibrarySessionRepository(store);
        var supervisor = new LibrarySessionSupervisor(
            repository, sessions, builder.Services.Find<IPlayTracker>());
        var daemon = builder.Services.Find<DaemonGateway>();
        var options = builder.Services.Find<ModuleOptions>()
            ?? new ModuleOptions(
                false, null, new Dictionary<string, string>(StringComparer.Ordinal));
        var installer = new LibraryInstaller(repository, installRecords, options);

        // Cards are read once at module load, like every other launcher contribution. A new or
        // removed recipe is visible to one-shot commands immediately and to a running daemon after
        // its module set reloads.
        foreach (var game in repository.ListAsync().GetAwaiter().GetResult())
            builder.AddGame(new LibraryGameStatus(repository, daemon, game.Id, game.Name));

        var artworkCache = new LibraryArtworkCache(options);
        builder.AddPlugin(
            LibraryProductPlugin.Id,
            new LibraryProductPlugin(new LibraryOperations(
                repository, managedRunners, managedComponents, installer, sessions, daemon,
                options, artworkCache)));
        builder.AddDoctorProbe(new LibraryDoctorProbe(repository, options));
        builder.AddDaemonHandler("library.play", supervisor.ResolveAsync);
    }
}
