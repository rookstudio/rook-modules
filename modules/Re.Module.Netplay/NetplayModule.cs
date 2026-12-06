using Re.Abi;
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
        var console = services.Find<INetplayConsole>() ?? new SystemNetplayConsole();
        var process = new RookNetProcess(sessions, new RookNetBinary(environment));
        builder.AddPlugin(
            NetplayProductPlugin.Id,
            new NetplayProductPlugin(new NetplayOperations(
                process,
                services.Require<NetplayGameRegistry>(),
                console)));
    }
}
