namespace Re.Module.Netplay;

/// <summary>The typed result of a host command, foreground or daemon-hosted. The invite code is a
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

/// <summary>The typed result of a join command, foreground or daemon-hosted.</summary>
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

/// <summary>The typed result of stopping one or all remembered sessions.</summary>
public sealed record NetplayLeaveView(int Stopped, int Cleared = 0);

/// <summary>The typed result of approving, denying, or kicking one guest.</summary>
public sealed record NetplayPeerActionView(
    string Action,
    string Outcome,
    string SessionId,
    string Guest);
