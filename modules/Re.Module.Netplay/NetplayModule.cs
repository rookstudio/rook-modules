using Re.Abi;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Netplay;

/// <summary>The game-neutral netplay extension: a foreground TCP tunnel over iroh, exposed as the
/// `rl party` surface. Game-specific host/join adapters are a later contribution.</summary>
public sealed class NetplayModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "netplay";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("party", "Host or join a co-op game over a direct tunnel", 30),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var environment = services.Require<IPlatformEnvironment>();
        var sessions = services.Require<IProcessSessions>();
        var paths = services.Find<IPlatformPaths>();
        var console = services.Find<INetplayConsole>() ?? new SystemNetplayConsole();
        var process = new RookNetProcess(sessions, new RookNetBinary(environment), environment);
        var sessionStore = paths is null ? null : new PartySessionStore(paths);
        var games = services.Require<NetplayGameRegistry>();
        var operations = new NetplayOperations(
            process,
            games,
            console,
            sessionStore,
            sessions,
            environment,
            new NetplayControlClient());
        var surfaceRegistry = services.Find<IModuleSurfaceRegistry>();
        if (surfaceRegistry is not null)
            surfaceRegistry.Register(
                new NetplaySurfaceProvider(
                    games,
                    sessionStore,
                    sessions,
                    operations,
                    services.Find<IGameStatusRegistry>()));
        // Party providers are live runtime contributions, not registration-time ones: the plugin
        // owns them so a validation registration (Register only) never mutates the live registry
        // and deactivation can withdraw them.
        builder.AddPlugin(
            NetplayProductPlugin.Id,
            new NetplayProductPlugin(
                operations,
                services.Find<PartyInviteRegistry>(),
                sessionStore,
                services.Find<TimeProvider>() ?? TimeProvider.System,
                sessions));
    }
}
