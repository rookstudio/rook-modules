using Re.Abi;
using Re.Contracts.Commands;
using Re.Module.Sdk;

namespace Re.Module.Netplay;

/// <summary>The netplay use cases exposed to the `rl party` surface.</summary>
internal interface IPartyOperations : IProductOperations;

/// <summary>Hosts one TCP game port and prints a `RLPARTY1` invite.</summary>
[Payload(typeof(NetplayHostView))]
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
    [property: Option("--udp-port", help:
        "Forward this local UDP port as well; omit when the game only uses TCP.")]
    int UdpPort = 0,
    [property: Flag("--udp", help: "Use the TCP port for UDP too.")]
    bool Udp = false,
    [property: Flag("--background", help:
        "Submit the session to the daemon so it survives this CLI process.")]
    bool Background = false,
    [property: Option("--session-id", help:
        "Internal session id used by a daemon-hosted background session.")]
    string? SessionId = null,
    [property: Flag("--yes", help: "Consent to opening a network listener and starting the sidecar.",
        Effect = ParamEffect.Network | ParamEffect.Process)]
    bool Yes = false,
    [property: Option("--relay", help:
        "Comma-separated custom iroh relay URLs (HTTPS). Overrides ROOK_NET_RELAY; "
        + "empty uses the public relays.")]
    string? Relay = null,
    [property: Flag("--admission", help:
        "Ask before admitting each guest; approve or deny with 'rl party approve"
        + "'/'rl party deny'.")]
    bool Admission = false);

/// <summary>Joins one `RLPARTY1` invite with a local proxy port.</summary>
[Payload(typeof(NetplayJoinView))]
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
    [property: Option("--udp-local-port", help:
        "Local UDP port for the proxy; 0 picks a free port when the invite carries UDP.")]
    int UdpLocalPort = 0,
    [property: Flag("--background", help:
        "Submit the session to the daemon so it survives this CLI process.")]
    bool Background = false,
    [property: Option("--session-id", help:
        "Internal session id used by a daemon-hosted background session.")]
    string? SessionId = null,
    [property: Flag("--launch", help:
        "Ask the game adapter to launch the client at the local proxy address.",
        Effect = ParamEffect.Process)]
    bool Launch = false,
    [property: Flag("--yes", help: "Consent to starting the sidecar and connecting to the host.",
        Effect = ParamEffect.Network | ParamEffect.Process)]
    bool Yes = false,
    [property: Option("--relay", help:
        "Comma-separated custom iroh relay URLs (HTTPS). Overrides ROOK_NET_RELAY; "
        + "empty uses the invite hints on join or the public relays.")]
    string? Relay = null,
    [property: Flag("--no-reconnect", help:
        "Do not reconnect automatically when the host connection drops.")]
    bool NoReconnect = false);


/// <summary>Lists netplay sessions remembered by this profile.</summary>
[Payload(typeof(NetplaySessionsView))]
[Command("re.product/party.status", Summary = "Show netplay sessions",
    Execution = CommandExecution.ReadOnly,
    Description =
        "Reads the local session records and asks the daemon which hosted operations are still "
        + "alive. A record left by a crashed daemon is reported as stale, never as running.",
    Examples = new[] { "rl party status" })]
internal sealed class PartyStatusCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyStatusInput>(service, "party.status");

/// <summary>No input for the session list.</summary>
internal sealed record PartyStatusInput();

/// <summary>Stops one or all daemon-hosted netplay sessions.</summary>
[Payload(typeof(NetplayLeaveView))]
[Command("re.product/party.leave", Summary = "Stop a netplay session",
    Execution = CommandExecution.ExternalHandoff,
    Description =
        "Cancels the daemon operation for a session and removes its local record. Without an id, "
        + "--all stops every remembered session. Foreground sessions are stopped with Ctrl+C.",
    Examples = new[] { "rl party leave 0123456789abcdef", "rl party leave --all" })]
internal sealed class PartyLeaveCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyLeaveInput>(service, "party.leave");

/// <summary>Input for stopping sessions.</summary>
internal sealed record PartyLeaveInput(
    [property: Argument("session", required: false, help:
        "Session id from 'rl party status'.")]
    string? Session = null,
    [property: Flag("--all", help: "Stop every remembered netplay session.")]
    bool All = false);

/// <summary>Approves one pending guest on a host with --admission.</summary>
[Payload(typeof(NetplayPeerActionView))]
[Command("re.product/party.approve", Summary = "Approve a pending guest",
    Execution = CommandExecution.Standard,
    Description =
        "Connects to the host session's loopback control socket and approves the guest. "
        + "Name the guest by its full endpoint id or a unique prefix.",
    Examples = new[] { "rl party approve 0123456789abcdef 3f5a1c2b9d8e" })]
internal sealed class PartyApproveCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyPeerInput>(service, "party.approve");

/// <summary>Denies one pending guest and refuses it on reconnect.</summary>
[Payload(typeof(NetplayPeerActionView))]
[Command("re.product/party.deny", Summary = "Deny a guest",
    Execution = CommandExecution.Standard,
    Description =
        "Connects to the host session's loopback control socket, denies the guest, and closes its "
        + "live connection. A denied guest is refused when it reconnects.",
    Examples = new[] { "rl party deny 0123456789abcdef 3f5a1c2b9d8e" })]
internal sealed class PartyDenyCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyPeerInput>(service, "party.deny");

/// <summary>Kicks one connected guest.</summary>
[Payload(typeof(NetplayPeerActionView))]
[Command("re.product/party.kick", Summary = "Kick a guest",
    Execution = CommandExecution.Standard,
    Description =
        "Connects to the host session's loopback control socket and closes the guest's live "
        + "connection. A kicked guest is refused when it reconnects.",
    Examples = new[] { "rl party kick 0123456789abcdef 3f5a1c2b9d8e" })]
internal sealed class PartyKickCommand(IPartyOperations service)
    : ProductCommand<IPartyOperations, PartyPeerInput>(service, "party.kick");

/// <summary>Input for approving, denying, or kicking one guest.</summary>
internal sealed record PartyPeerInput(
    [property: Argument("session", position: 0, help:
        "Host session id or operation id from 'rl party status'.")]
    string Session,
    [property: Argument("guest", position: 1, help:
        "Guest endpoint id or a unique prefix.")]
    string Guest);

/// <summary>Registers the party commands.</summary>
internal static class PartyCommandRegistration
{
    internal static void AddPartyCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<PartyHostCommand, PartyHostInput, ProductCommandResult>();
        builder.AddCommand<PartyJoinCommand, PartyJoinInput, ProductCommandResult>();
        builder.AddCommand<PartyStatusCommand, PartyStatusInput, ProductCommandResult>();
        builder.AddCommand<PartyLeaveCommand, PartyLeaveInput, ProductCommandResult>();
        builder.AddCommand<PartyApproveCommand, PartyPeerInput, ProductCommandResult>();
        builder.AddCommand<PartyDenyCommand, PartyPeerInput, ProductCommandResult>();
        builder.AddCommand<PartyKickCommand, PartyPeerInput, ProductCommandResult>();
    }
}
