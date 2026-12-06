using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;

namespace Re.Module.Netplay;

/// <summary>The netplay use cases exposed to the `rl party` surface.</summary>
internal interface IPartyOperations : IProductOperations;

/// <summary>Hosts one TCP game port and prints a `RLPARTY1` invite.</summary>
[Command("re.product/party.host", Summary = "Host a game port over an iroh tunnel",
    Execution = CommandExecution.ExternalHandoff,
    Description =
        "Starts the rook-net sidecar, forwards one TCP game port, and prints an RLPARTY1 invite. "
        + "Omit PORT to ask an installed game adapter to discover the local world automatically. "
        + "The command stays in the foreground while the session is alive; Ctrl+C stops it. "
        + "Requires --yes because it opens a network listener and starts a process.",
    Examples = new[]
    {
        "rl party host 25565 --game example-game --yes",
        "rl party host --game example-game --yes",
        "rl party host 7777 --game co-op --ttl 3600 --yes",
    })]
internal sealed class PartyHostCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyHostInput>(service, "party.host");

/// <summary>Input for a host session.</summary>
internal sealed record PartyHostInput(
    [property: Argument("port", required: false, help:
        "Local TCP port of the game or dedicated server; omit or pass 0 to let the game adapter "
        + "discover a running LAN world.")]
    int Port = 0,
    [property: Option("--game", help: "Game id recorded in the invite; defaults to generic.")]
    string Game = "generic",
    [property: Option("--ttl", help: "Session lifetime in seconds; defaults to 7200.")]
    int TtlSeconds = 7200,
    [property: Flag("--yes", help: "Consent to opening a network listener and starting the sidecar.",
        Effect = ParamEffect.Network | ParamEffect.Process)]
    bool Yes = false);

/// <summary>Joins one `RLPARTY1` invite with a local proxy port.</summary>
[Command("re.product/party.join", Summary = "Join a game through an RLPARTY1 invite",
    Execution = CommandExecution.ExternalHandoff,
    Description =
        "Starts the rook-net sidecar, exposes the host's game port on 127.0.0.1, and prints the "
        + "local address to enter in the game. With --launch the game adapter starts the selected "
        + "client and injects that address. The command stays in the foreground while the session "
        + "is alive; Ctrl+C stops it. Requires --yes because it starts a process and connects to "
        + "the host.",
    Examples = new[]
    {
        "rl party join RLPARTY1:... --yes",
        "rl party join RLPARTY1:... --launch --yes",
        "rl party join RLPARTY1:... --launch --instance MyWorld --yes",
    })]
internal sealed class PartyJoinCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyJoinInput>(service, "party.join");

/// <summary>Input for a join session.</summary>
internal sealed record PartyJoinInput(
    [property: Argument("code", help: "The RLPARTY1 invite code.")]
    string Code,
    [property: Option("--local-port", help:
        "Local TCP port for the proxy; 0 picks a free port. Defaults to 0.")]
    int LocalPort = 0,
    [property: Option("--ttl", help: "Session lifetime in seconds; defaults to 7200.")]
    int TtlSeconds = 7200,
    [property: Option("--instance", help:
        "Game instance to launch with --launch; defaults to the game module's selected instance.")]
    string? Instance = null,
    [property: Flag("--launch", help:
        "Ask the game adapter to launch the client at the local proxy address.",
        Effect = ParamEffect.Process)]
    bool Launch = false,
    [property: Flag("--yes", help: "Consent to starting the sidecar and connecting to the host.",
        Effect = ParamEffect.Network | ParamEffect.Process)]
    bool Yes = false);

/// <summary>Registers the party commands.</summary>
internal static class PartyCommandRegistration
{
    internal static void AddPartyCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<PartyHostCommand, PartyHostInput, ProductCommandResult>();
        builder.AddCommand<PartyJoinCommand, PartyJoinInput, ProductCommandResult>();
    }
}
