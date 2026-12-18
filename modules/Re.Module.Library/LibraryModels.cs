namespace Re.Module.Library;

/// <summary>One session row for a running/history surface. It is a projection of the platform's
/// durable play session, not a second ledger.</summary>
public sealed record LibrarySessionView(
    string Id,
    string GameId,
    string ProfileId,
    string ProfileName,
    string State,
    bool Running,
    int? ProcessId,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int? ExitCode,
    long PlaytimeSeconds,
    string? Command,
    string? Error);

/// <summary>A running list or retained session history.</summary>
public sealed record LibrarySessionList(
    IReadOnlyList<LibrarySessionView> Sessions,
    bool RunningOnly);

/// <summary>The result of requesting a stop for one platform session.</summary>
public sealed record LibrarySessionActionResult(
    bool Accepted,
    bool Preview,
    string Action,
    string? SessionId,
    string GameId,
    string? State,
    string? Message,
    string? ErrorCode,
    string? Next);

/// <summary>The result of one unified play request. A local recipe starts through the platform
/// launch workflow; a game entry returns the game's own typed next command. The flat fields keep
/// the shape older library clients read.</summary>
public sealed record LibraryLaunchResult(
    bool Accepted,
    bool Preview,
    string Action,
    string Id,
    string? ProfileId,
    string? ProcessId,
    string? Command,
    string? ErrorCode,
    string? Error,
    string? Warning,
    string? Next,
    LibraryEntryView? Status,
    string? OperationId = null,
    int? ExitCode = null,
    bool Supervised = false,
    LibraryEntryView? Entry = null);

/// <summary>The stable core-library error codes.</summary>
public static class LibraryErrors
{
    /// <summary>An option value is malformed.</summary>
    public const string Invalid = "library.invalid";

    /// <summary>The entry does not exist.</summary>
    public const string NotFound = "library.not-found";

    /// <summary>The operating system refused to start the process.</summary>
    public const string LaunchFailed = "library.launch-failed";

    /// <summary>The requested session does not exist in the retained history.</summary>
    public const string SessionNotFound = "library.session-not-found";

    /// <summary>The session already ended or was abandoned.</summary>
    public const string SessionNotRunning = "library.session-not-running";

    /// <summary>The session is not owned by a durable managed process.</summary>
    public const string SessionUntracked = "library.session-untracked";
}
