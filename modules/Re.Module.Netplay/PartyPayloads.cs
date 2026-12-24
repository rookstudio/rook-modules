namespace Re.Module.Netplay;

/// <summary>The typed result of a host command, foreground or background. The invite code is a
/// user-facing capability; no sidecar token, control token, or endpoint ticket is ever included.</summary>
public sealed record NetplayHostView(
    string SessionId,
    string Role,
    string GameId,
    string OperationId,
    string? Code,
    string? Address,
    int Port,
    int? UdpPort,
    string Transport,
    string ExpiresAt,
    string Status);

/// <summary>The typed result of a join command, foreground or background.</summary>
public sealed record NetplayJoinView(
    string SessionId,
    string Role,
    string GameId,
    string OperationId,
    string Address,
    int Port,
    int? UdpPort,
    string Transport,
    string ExpiresAt,
    string Status);

/// <summary>The private preview reply for one invite: the parsed identity and bounds only. The
/// endpoint ticket, session token and raw code are never part of this payload.</summary>
internal sealed record NetplayInvitePreviewOutput(
    string SessionId,
    string GameId,
    string? GameName,
    string? HostName,
    int Port,
    int? UdpPort,
    string Protocol,
    string ExpiresAt);

/// <summary>The private join reply: the local loopback proxy address and session facts. No invite
/// code, sidecar token or endpoint ticket is included.</summary>
internal sealed record NetplayJoinOutput(
    string SessionId,
    string GameId,
    string Role,
    string Address,
    int Port,
    int? UdpPort,
    string Status,
    string ExpiresAt);

/// <summary>One row of the private session summary exchange. It names the snapshot's stop form
/// item so the desktop can submit the reviewed form; no code or control capability is present.</summary>
internal sealed record NetplaySessionExchangeRow(
    string SessionId,
    string GameId,
    string Role,
    string State,
    bool Live,
    int? Players,
    int? LatencyMs,
    string? Address,
    int? Port,
    int? UdpPort,
    string? StopItemId,
    string? HostName,
    string? ExpiresAt);

/// <summary>One hostable game row for the host picker, carrying the real display name and the
/// exact snapshot host form item/revision so the reviewed form stays authoritative.</summary>
internal sealed record NetplayGameExchangeRow(
    string GameId,
    string DisplayName,
    string HostItemId,
    string HostRevision);

/// <summary>The typed result of stopping one or all remembered sessions.</summary>
public sealed record NetplayLeaveView(int Stopped, int Cleared = 0);

/// <summary>The typed result of approving, denying, or kicking one guest.</summary>
public sealed record NetplayPeerActionView(
    string Action,
    string Outcome,
    string SessionId,
    string Guest);
