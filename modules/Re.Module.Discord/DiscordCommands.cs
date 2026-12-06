using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Discord;

/// <summary>Reads the last daemon observation and the persisted opt-in.</summary>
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
[Command("re.product/discord.enable", Summary = "Enable Discord Rich Presence",
    Execution = CommandExecution.Standard,
    Description =
        "Stores the public application id of a Discord application and asks the daemon to publish "
        + "the current play session. No Discord login, OAuth token or Social SDK is involved. "
        + "The application id is not a secret.",
    Examples = new[] { "rl discord enable 123456789012345678" })]
internal sealed class DiscordEnableCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordEnableInput>(service, "discord.enable");

internal sealed record DiscordEnableInput(
    [property: Argument("client-id", required: false, help:
        "Public Discord application id (15-22 digits); omit to reuse a stored or environment id.")]
    string? ClientId = null);

/// <summary>Clears the activity and stops publishing it.</summary>
[Command("re.product/discord.disable", Summary = "Disable Discord Rich Presence",
    Execution = CommandExecution.Standard,
    Description =
        "Stops publishing the current game and clears the activity on Discord. The daemon keeps "
        + "running; this only removes the opt-in.",
    Examples = new[] { "rl discord disable" })]
internal sealed class DiscordDisableCommand(IDiscordOperations service)
    : ProductCommand<IDiscordOperations, DiscordDisableInput>(service, "discord.disable");

internal sealed record DiscordDisableInput();

internal static class DiscordCommandRegistration
{
    internal static void AddDiscordCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<DiscordStatusCommand, DiscordStatusInput, ProductCommandResult>();
        builder.AddCommand<DiscordEnableCommand, DiscordEnableInput, ProductCommandResult>();
        builder.AddCommand<DiscordDisableCommand, DiscordDisableInput, ProductCommandResult>();
    }
}
