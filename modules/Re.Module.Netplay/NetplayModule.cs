using Re.Abi;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Platform;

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
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var environment = services.Require<IPlatformEnvironment>();
        var sessions = services.Require<IProcessSessions>();
        var paths = services.Find<IPlatformPaths>();
        var console = services.Find<INetplayConsole>() ?? new SystemNetplayConsole();
        var process = new RookNetProcess(sessions, new RookNetBinary(environment), environment);
        var daemon = services.Find<DaemonGateway>() is { } gateway
            ? new NetplayDaemon(gateway)
            : null;
        var sessionStore = paths is null ? null : new PartySessionStore(paths);
        // New daemons mark only interactive command sessions; older ones had just
        // RL_DAEMON_HOSTED plus the machine-stream flags. Keep accepting both so a 1.1 provider
        // package does not recurse inside an old daemon command child.
        var hosted =
            string.Equals(
                environment.GetEnvironmentVariable("RL_DAEMON_COMMAND_SESSION"),
                "1",
                StringComparison.Ordinal)
            || (string.Equals(
                    environment.GetEnvironmentVariable("RL_DAEMON_HOSTED"),
                    "1",
                    StringComparison.Ordinal)
                && string.Equals(
                    environment.GetEnvironmentVariable("RL_PROGRESS_STREAM"),
                    "1",
                    StringComparison.Ordinal));
        var operations = new NetplayOperations(
            process,
            services.Require<NetplayGameRegistry>(),
            console,
            sessionStore,
            daemon,
            hosted,
            sessions,
            environment,
            new NetplayControlClient());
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
