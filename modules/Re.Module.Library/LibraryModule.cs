using Re.Abi;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Platform;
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
        var playTracker = builder.Services.Find<IPlayTracker>();
        // The durable process-session seam is optional only for a host that predates it. The
        // module still registers, and the supervisor keeps the old in-operation lifetime.
        var processSessions = builder.Services.Find<IProcessSessions>();
        var sessions = new LibrarySessionRepository(
            store, processSessions, playTracker, repository);
        var supervisor = new LibrarySessionSupervisor(
            repository, sessions, processSessions, playTracker);
        var daemon = builder.Services.Find<DaemonGateway>();
        var options = builder.Services.Find<ModuleOptions>()
            ?? new ModuleOptions(
                false, null, new Dictionary<string, string>(StringComparer.Ordinal));
        var installer = new LibraryInstaller(repository, installRecords, options);

        // Cards come from a provider, not a registration-time read: a recipe imported or removed
        // while the daemon runs is visible on the next surface read without a module reload. An
        // older host that does not seed IGameStatusRegistry keeps the registration-time cards.
        var registry = builder.Services.Find<IGameStatusRegistry>();
        if (registry is not null)
        {
            registry.AddProvider(new LibraryGameStatusProvider(repository, daemon));
        }
        else
        {
            foreach (var game in repository.ListAsync().GetAwaiter().GetResult())
                builder.AddGame(new LibraryGameStatus(repository, daemon, game.Id, game.Name));
        }

        var artworkCache = new LibraryArtworkCache(options);
        var http = builder.Services.Find<HttpClient>();
        builder.AddPlugin(
            LibraryProductPlugin.Id,
            new LibraryProductPlugin(new LibraryOperations(
                repository, managedRunners, managedComponents, installer, sessions, daemon,
                options, artworkCache, http)));
        builder.AddDoctorProbe(new LibraryDoctorProbe(repository, options));
        builder.AddDaemonHandler("library.play", supervisor.ResolveAsync);
    }
}
