using Re.Module.Sdk;
using Re.Product;
using Re.Steam;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Steam;

/// <summary>The generic Steam game surface: list the local library, inspect one app, inspect or
/// request its Workshop content, and hand install, verification and launch to Steam's own client.
/// It is an extension module, not a game ecosystem, so the launcher stays free of game names while
/// any Steam title can be reached by app id.</summary>
public sealed class SteamModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "steam";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("steam", "Inspect, download, install and launch Steam games", 30),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.Require<ModuleOptions>();
        var root = options.Setting("RL_STEAM_ROOT")
            ?? options.Setting("RELIB_STEAM_ROOT");
        var home = options.Setting("RL_STEAM_HOME");
        var discoveryOptions = new SteamDiscoveryOptions(Root: root, Home: home);
        var environment = SteamEnvironment.DiscoverAll(discoveryOptions);
        var discovery = environment is null
            ? SteamEnvironment.Describe(discoveryOptions)
            : new SteamDiscoveryReport(
                environment.Root,
                environment.SearchedRoots,
                environment.Libraries.Select(library => library.Root).ToArray(),
                environment.DiscoveryDetail);
        var client = environment is null ? null : new SteamClient(environment);
        var catalog = new SteamCatalog(environment, client, discovery);

        // Each installed game is a home-screen card, not a second ecosystem. Steam owns the
        // library, so the cards come from a provider that re-discovers it on a short TTL: an app
        // installed or removed while the launcher runs appears on the next surface read. An older
        // host that does not seed IGameStatusRegistry keeps the registration-time cards.
        var registry = builder.Services.Find<IGameStatusRegistry>();
        if (registry is not null)
        {
            registry.AddProvider(new SteamGameStatusProvider(
                discoveryOptions,
                time: builder.Services.Find<TimeProvider>()));
        }
        else
        {
            foreach (var app in catalog.Games)
                builder.AddGame(new SteamGameStatus(catalog, app.AppId));
        }

        builder.AddPlugin(SteamProductPlugin.Id, new SteamProductPlugin(catalog));
        builder.AddDoctorProbe(new SteamDoctorProbe(catalog));
    }
}
