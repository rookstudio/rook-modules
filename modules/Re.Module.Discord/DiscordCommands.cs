using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Discord;

/// <summary>Reads the last daemon observation and the persisted opt-in.</summary>
[Payload(typeof(DiscordStatusView))]
[Command("re.product/discord.status", Summary = "Show Discord Rich Presence state",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Reports the persisted opt-in, whether the daemon is observing play sessions, and the "
        + "last activity Discord accepted. It never opens a second Rich Presence connection.",
    Examples = new[] { "rl discord status" })]
internal sealed class DiscordStatusCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordStatusInput>(service, "discord.status");

internal sealed record DiscordStatusInput();

/// <summary>Turns on Rich Presence for the public Discord application id.</summary>
[Payload(typeof(DiscordSettingsView))]
[Command("re.product/discord.enable", Summary = "Enable Discord Rich Presence",
    Execution = CommandExecution.Standard,
    Description =
        "Turns on Rich Presence and asks the daemon to publish the current play session. The "
        + "public Rook application id is built in; pass an id only to use another Discord "
        + "application. No Discord login, OAuth token or Social SDK is involved.",
    Examples = new[] { "rl discord enable", "rl discord enable 123456789012345678" })]
internal sealed class DiscordEnableCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordEnableInput>(service, "discord.enable");

internal sealed record DiscordEnableInput(
    [property: Argument("client-id", required: false, help:
        "Optional public Discord application id (15-22 digits); the built-in Rook id is used "
        + "when omitted.")]
    string? ClientId = null);

/// <summary>Clears the activity and stops publishing it.</summary>
[Payload(typeof(DiscordSettingsView))]
[Command("re.product/discord.disable", Summary = "Disable Discord Rich Presence",
    Execution = CommandExecution.Standard,
    Description =
        "Stops publishing the current game and clears the activity on Discord. The daemon keeps "
        + "running; this only removes the opt-in.",
    Examples = new[] { "rl discord disable" })]
internal sealed class DiscordDisableCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordDisableInput>(service, "discord.disable");

internal sealed record DiscordDisableInput();

/// <summary>Sets or clears one game's presence policy.</summary>
[Payload(typeof(DiscordGameModeView))]
[Command("re.product/discord.game", Summary = "Override Discord presence for one game",
    Execution = CommandExecution.Standard,
    Description =
        "auto publishes Rook activity unless the game declares its own Rich Presence; rook always "
        + "publishes Rook activity; native clears Rook activity and leaves the game's own Discord "
        + "RPC in control. --clear removes the override.",
    Examples = new[]
    {
        "rl discord game example-game auto",
        "rl discord game example-game native",
        "rl discord game example-game --clear",
    })]
internal sealed class DiscordGameCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordGameInput>(service, "discord.game");

internal sealed record DiscordGameInput(
    [property: Argument("game-id", help: "Stable game id, for example example-game.")]
    string GameId,
    [property: Argument("mode", required: false, help: "auto, rook, or native.")]
    string? Mode = null,
    [property: Flag("--clear", help: "Remove this game's override.")]
    bool Clear = false);

/// <summary>Lists the persisted per-game overrides.</summary>
[Payload(typeof(DiscordGamesView))]
[Command("re.product/discord.games", Summary = "List Discord game overrides",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Shows the global default game mode and every per-game auto/rook/native override.",
    Examples = new[] { "rl discord games" })]
internal sealed class DiscordGamesCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordGamesInput>(service, "discord.games");

internal sealed record DiscordGamesInput();

/// <summary>Enables or disables Discord join delivery, or joins a pending/explicit RLPARTY1
/// secret after confirmation. Discord never auto-joins: the command is the consent boundary.
/// The join path delegates to <c>IPartyJoinService</c>, whose successful payload is the
/// provider-owned typed result (the netplay module's join view), while the opt-in paths return a
/// local <see cref="DiscordSettingsView"/>; the contract-4 declaration has one payload type slot,
/// so this command intentionally leaves the catalog hint unset until a shared neutral join-payload
/// contract exists.</summary>
[Command("re.product/discord.join", Summary = "Join a Discord party invite",
    Execution = CommandExecution.Standard,
    Description =
        "Records the join opt-in, shows the pending RLPARTY1 invite Discord delivered, or joins it "
        + "with --yes. A join request without a secret is never guessed; ask the host for the code.",
    Examples = new[]
    {
        "rl discord join --enable",
        "rl discord join",
        "rl discord join --yes",
        "rl discord join RLPARTY1:... --yes",
    })]
internal sealed class DiscordJoinCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordJoinInput>(service, "discord.join");

internal sealed record DiscordJoinInput(
    [property: Option("--code", help: "Explicit RLPARTY1 invite instead of the pending one.")]
    string? Code = null,
    [property: Flag("--yes", help: "Confirm starting netplay and joining the host.",
        Effect = ParamEffect.Network | ParamEffect.Process)]
    bool Yes = false,
    [property: Flag("--enable", help: "Publish the join secret in Discord presence.")]
    bool Enable = false,
    [property: Flag("--disable", help: "Stop publishing the join secret.")]
    bool Disable = false);

internal static class DiscordCommandRegistration
{
    internal static void AddDiscordCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<DiscordStatusCommand, DiscordStatusInput, ProductCommandResult>();
        builder.AddCommand<DiscordEnableCommand, DiscordEnableInput, ProductCommandResult>();
        builder.AddCommand<DiscordDisableCommand, DiscordDisableInput, ProductCommandResult>();
        builder.AddCommand<DiscordGameCommand, DiscordGameInput, ProductCommandResult>();
        builder.AddCommand<DiscordGamesCommand, DiscordGamesInput, ProductCommandResult>();
        builder.AddCommand<DiscordJoinCommand, DiscordJoinInput, ProductCommandResult>();
    }
}
