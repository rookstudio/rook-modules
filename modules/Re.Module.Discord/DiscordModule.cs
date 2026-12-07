using Re.Abi;
using Re.Platform;
using Re.Module.Sdk;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Discord;

/// <summary>The game-neutral Discord Rich Presence provider. It reads the platform play ledger and
/// publishes only generic activity fields through Discord's local IPC; it does not require
/// Discord login, OAuth, the Social SDK or a game-specific adapter.</summary>
public sealed class DiscordModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "discord";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("discord", "Publish the current game to Discord Rich Presence", 45),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var store = services.Require<IStore>();
        var environment = services.Require<IPlatformEnvironment>();
        var options = services.Find<ModuleOptions>()
            ?? new ModuleOptions(
                false, null, new Dictionary<string, string>(StringComparer.Ordinal));
        var time = services.Find<TimeProvider>() ?? TimeProvider.System;
        var settings = new DiscordSettingsStore(store, options);
        var gameModes = new DiscordGameModeStore(store);
        var states = new DiscordStateStore(store);
        var service = new DiscordPresenceService(
            settings,
            gameModes,
            states,
            services.Find<IPlayStats>(),
            options,
            environment,
            time,
            pendingJoins: new DiscordPendingJoinStore(store),
            parties: services.Find<PartyInviteRegistry>());
        builder.AddPlugin(DiscordProductPlugin.Id, new DiscordProductPlugin(service));
    }
}
