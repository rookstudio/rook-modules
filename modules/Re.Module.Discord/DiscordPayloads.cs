using Re.Product.Api;

namespace Re.Module.Discord;

/// <summary>The typed machine payload of <c>discord status</c>. The next step is a typed
/// <see cref="NextAction"/> rather than prose or an argv line.</summary>
public sealed record DiscordStatusView(
    bool Enabled,
    string? ClientId,
    bool DaemonRunning,
    bool Connected,
    string? Activity,
    string DefaultGameMode,
    bool JoinEnabled,
    string Updated,
    string? PendingJoin,
    string? PendingJoinError,
    string? GameId,
    string? GameMode,
    string? Endpoint,
    string? Error,
    NextAction? NextAction);

/// <summary>The typed machine payload of the Discord opt-in mutations.</summary>
public sealed record DiscordSettingsView(
    bool Enabled,
    string? ClientId,
    bool JoinEnabled,
    NextAction? NextAction);

/// <summary>The typed machine payload of one Discord game override.</summary>
public sealed record DiscordGameModeView(
    string GameId,
    string Mode,
    NextAction? NextAction);

/// <summary>The typed machine payload of <c>discord games</c>.</summary>
public sealed record DiscordGamesView(
    string DefaultGameMode,
    IReadOnlyDictionary<string, string> Overrides,
    NextAction? NextAction);
