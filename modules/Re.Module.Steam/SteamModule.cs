using Re.Module.Sdk;
using Re.Steam;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Steam;

/// <summary>The generic Steam game surface: list the local library, inspect one app, and hand
/// install and launch to Steam. It is an extension module, not a game ecosystem, so the launcher
/// stays free of game names while any Steam title can be reached by app id.</summary>
public sealed class SteamModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "steam";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("steam", "Inspect, install and launch Steam games", 30),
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

        // Each installed game is a home-screen card, not a second ecosystem. The cards carry the
        // same local facts the status page reads and keep Steam as the external store that owns
        // install, updates and launch.
        foreach (var app in catalog.Games)
            builder.AddLauncherGame(new SteamLauncherGame(catalog, app.AppId));

        builder.AddPlugin(SteamProductPlugin.Id, new SteamProductPlugin(catalog));
        builder.AddDoctorProbe(new SteamDoctorProbe(catalog));
    }
}
