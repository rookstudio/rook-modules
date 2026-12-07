using System.Text.Json.Serialization;

namespace Re.Module.Library;

/// <summary>One local game in the library. A game owns presentation metadata, artwork and one or
/// more launch profiles; the game files are already installed unless a profile names an installer
/// that is outside this module's current scope. Paths are stored as entered, with <c>~</c>
/// expanded, so a missing file stays visible instead of being silently rewritten.</summary>
public sealed record LocalGame(
    string Id,
    string Name,
    string? SortName = null,
    LocalGameMetadata? Metadata = null,
    LocalGameArtwork? Artwork = null,
    IReadOnlyList<LocalLaunchProfile>? Profiles = null,
    IReadOnlyList<string>? Categories = null,
    IReadOnlyList<string>? Tags = null,
    bool Favorite = false,
    bool Hidden = false,
    string? Notes = null,
    DateTimeOffset? AddedAt = null,
    DateTimeOffset? LastLaunchedAt = null,
    long PlaytimeSeconds = 0,
    int LaunchCount = 0)
{
    /// <summary>The current on-disk shape. A record without this value predates the nested
    /// metadata/profile model and is reported as an empty recipe rather than guessed at.</summary>
    public int SchemaVersion { get; init; } = 2;

    [JsonIgnore]
    public LocalGameMetadata MetadataOrEmpty => Metadata ?? new LocalGameMetadata();

    [JsonIgnore]
    public LocalGameArtwork ArtworkOrEmpty => Artwork ?? new LocalGameArtwork();

    [JsonIgnore]
    public IReadOnlyList<LocalLaunchProfile> ProfileList =>
        Profiles ?? [];

    /// <summary>The profile a play command uses when no explicit profile is named. The first
    /// profile is the default when a record has no explicit marker.</summary>
    [JsonIgnore]
    public LocalLaunchProfile? DefaultProfile =>
        ProfileList.FirstOrDefault(profile => profile.IsDefault) ?? ProfileList.FirstOrDefault();

    /// <summary>The stable display sort key, falling back to the display name.</summary>
    [JsonIgnore]
    public string SortKey =>
        string.IsNullOrWhiteSpace(SortName) ? Name : SortName.Trim();

    public LocalLaunchProfile? FindProfile(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? DefaultProfile
            : ProfileList.FirstOrDefault(profile =>
                profile.Id.Equals(id.Trim(), StringComparison.Ordinal));
}

/// <summary>Optional catalogue facts that do not participate in launching.</summary>
public sealed record LocalGameMetadata(
    int? Year = null,
    string? Developer = null,
    string? Publisher = null,
    string? Platform = null,
    string? Description = null,
    IReadOnlyList<string>? Genres = null,
    string? Source = null,
    string? SourceId = null)
{
    [JsonIgnore]
    public IReadOnlyList<string> GenreList => Genres ?? [];
}

/// <summary>Local image paths. Each surface picks the role it can draw; a missing file is a
/// presentation fallback, not a broken recipe.</summary>
public sealed record LocalGameArtwork(
    string? Logo = null,
    string? Cover = null,
    string? Banner = null,
    string? Hero = null,
    string? Icon = null)
{
    /// <summary>The first present image, used by surfaces that have only one image slot.</summary>
    [JsonIgnore]
    public string? Primary => Logo ?? Cover ?? Banner ?? Hero ?? Icon;
}

/// <summary>One named launch recipe for a game. A profile keeps the runner seam explicit: the
/// executable is the game file, the optional runner wraps it, and the launcher never shell-
/// interpolates either.</summary>
public sealed record LocalLaunchProfile(
    string Id,
    string Name,
    string Executable,
    string Runner = "native",
    string? RunnerArguments = null,
    string? WorkingDirectory = null,
    string? Prefix = null,
    string? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    bool IsDefault = false,
    string RunnerKind = "",
    string? WineArch = null,
    IReadOnlyDictionary<string, string>? DllOverrides = null,
    IReadOnlyList<string>? Wrappers = null,
    string? RunnerId = null)
{
    private static readonly IReadOnlyDictionary<string, string> EmptyEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The environment actually used at launch; absent means empty.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> EnvironmentOrEmpty =>
        Environment ?? EmptyEnvironment;

    [JsonIgnore]
    public IReadOnlyDictionary<string, string> DllOverridesOrEmpty =>
        DllOverrides ?? EmptyEnvironment;

    [JsonIgnore]
    public IReadOnlyList<string> WrappersOrEmpty => Wrappers ?? [];
}

/// <summary>One row in the local library listing.</summary>
public sealed record LocalGameView(
    string Id,
    string Name,
    string? SortName,
    int? Year,
    string? Developer,
    string? Platform,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Tags,
    string Runner,
    string RunnerKind,
    int ProfileCount,
    bool Favorite,
    bool Hidden,
    bool Ready,
    string Summary,
    DateTimeOffset? LastLaunchedAt,
    long PlaytimeSeconds,
    string? ArtworkPath);

/// <summary>The whole local library listing.</summary>
public sealed record LocalGameList(
    IReadOnlyList<LocalGameView> Games,
    int Total);

/// <summary>One launch profile's readiness as a status page sees it.</summary>
public sealed record LocalLaunchProfileStatus(
    string Id,
    string Name,
    string? RunnerId,
    string Runner,
    string RunnerKind,
    string? WineArch,
    IReadOnlyList<string> DllOverrides,
    IReadOnlyList<string> Wrappers,
    string Executable,
    string? WorkingDirectory,
    string? Prefix,
    string? Arguments,
    IReadOnlyList<string> EnvironmentKeys,
    bool ExecutableFound,
    bool RunnerFound,
    bool WorkingDirectoryFound,
    bool PrefixFound,
    bool Ready,
    bool IsDefault,
    string Summary,
    string Command);

/// <summary>The local facts a status page and a GUI read for one game. The flat runner fields
/// describe the selected profile; <see cref="Profiles"/> carries every recipe.</summary>
public sealed record LocalGameStatus(
    string Id,
    string Name,
    string? SortName,
    int? Year,
    string? Developer,
    string? Publisher,
    string? Platform,
    string? Description,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Tags,
    bool Favorite,
    bool Hidden,
    string? Notes,
    string? LogoPath,
    bool LogoFound,
    string? CoverPath,
    bool CoverFound,
    string Runner,
    string RunnerKind,
    string? RunnerId,
    string? WineArch,
    IReadOnlyList<string> DllOverrides,
    IReadOnlyList<string> Wrappers,
    string Executable,
    string? WorkingDirectory,
    string? Prefix,
    string? Arguments,
    IReadOnlyList<string> EnvironmentKeys,
    bool ExecutableFound,
    bool RunnerFound,
    bool WorkingDirectoryFound,
    bool PrefixFound,
    bool Ready,
    string Summary,
    string? Next,
    string Command,
    string? DefaultProfileId,
    IReadOnlyList<LocalLaunchProfileStatus> Profiles,
    DateTimeOffset? AddedAt,
    DateTimeOffset? LastLaunchedAt,
    long PlaytimeSeconds,
    int LaunchCount,
    string? SelectedProfileId = null);

/// <summary>The result of starting or running a prefix configuration tool. A GUI tool returns
/// immediately with its process id; winetricks waits and reports its exit code.</summary>
public sealed record PrefixToolResult(
    string Action,
    string GameId,
    string ProfileId,
    string Tool,
    string? Prefix,
    string? Command,
    bool Preview,
    string? ProcessId,
    int? ExitCode,
    string? ErrorCode,
    string? Error,
    string? Next);

/// <summary>The result of a local launch request. A supervised daemon launch carries an operation
/// id, exit code and playtime; an explicit <c>--untracked</c> launch returns only a process id.</summary>
public sealed record LocalGameActionResult(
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
    LocalGameStatus? Status,
    string? OperationId = null,
    int? ExitCode = null,
    bool Supervised = false);

/// <summary>One portable library document. It contains recipes and presentation metadata; game
/// files, prefixes and runner installations stay outside it.</summary>
public sealed record LibraryExport(
    int SchemaVersion,
    IReadOnlyList<LocalGame> Games);

/// <summary>The result of importing local recipes from another launcher. Import is additive and
/// never edits an existing entry; duplicates are reported as skipped.</summary>
public sealed record LibraryImportResult(
    string Source,
    int Found,
    int Imported,
    int Skipped,
    IReadOnlyList<LibraryImportEntry> Entries,
    string? Detail);

/// <summary>One candidate found by an import, with its stable outcome.</summary>
public sealed record LibraryImportEntry(
    string Id,
    string Name,
    string Source,
    string Status,
    string? Detail);

/// <summary>The stable lifecycle states of one launch session.</summary>
public static class LocalSessionStates
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Exited = "exited";
    public const string Stopped = "stopped";
    public const string Failed = "failed";
    public const string Abandoned = "abandoned";
}

/// <summary>One supervised launch owned by the background daemon. A durable process session is
/// the primary handle and works after a daemon restart; the pid and start time remain a verified
/// fallback for records written before the process-session ledger.</summary>
public sealed record LocalSession(
    string Id,
    string GameId,
    string ProfileId,
    string ProfileName,
    string Command,
    string State,
    int? ProcessId,
    DateTimeOffset? ProcessStartedAt,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int? ExitCode,
    long PlaytimeSeconds,
    string? Error,
    string? ProcessSessionId = null);

/// <summary>One session row for a running/history surface.</summary>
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

/// <summary>The result of requesting a stop for one supervised session.</summary>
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

/// <summary>The stable local-library error codes.</summary>
public static class LocalGameErrors
{
    /// <summary>The id is empty or contains characters outside the stable slug alphabet.</summary>
    public const string IdInvalid = "library.id-invalid";

    /// <summary>An option value is malformed, such as an invalid environment assignment.</summary>
    public const string Invalid = "library.invalid";

    /// <summary>The entry does not exist.</summary>
    public const string NotFound = "library.not-found";

    /// <summary>An entry with this id already exists.</summary>
    public const string Duplicate = "library.duplicate";

    /// <summary>The executable is missing.</summary>
    public const string ExecutableMissing = "library.executable-missing";

    /// <summary>The configured runner is not on PATH and is not an existing file.</summary>
    public const string RunnerMissing = "library.runner-missing";

    /// <summary>The working directory does not exist.</summary>
    public const string WorkingDirectoryMissing = "library.workdir-missing";

    /// <summary>The operating system refused to start the process.</summary>
    public const string LaunchFailed = "library.launch-failed";

    /// <summary>Removing an entry needs the explicit <c>--yes</c> flag.</summary>
    public const string RemoveConfirmation = "library.remove-confirmation";

    /// <summary>The requested import source is not one of the local scanners.</summary>
    public const string ImportSourceInvalid = "library.import-source-invalid";

    /// <summary>The import source is absent or unreadable.</summary>
    public const string ImportSourceMissing = "library.import-source-missing";

    /// <summary>An import produced no recipes because the source failed.</summary>
    public const string ImportFailed = "library.import-failed";

    /// <summary>Artwork cannot be copied or downloaded into the managed cache.</summary>
    public const string ArtworkFailed = "library.artwork-failed";

    /// <summary>An artwork URL is not an absolute HTTP(S) URL.</summary>
    public const string ArtworkInvalid = "library.artwork-invalid";

    /// <summary>Online metadata was requested for a game without a provider identity.</summary>
    public const string MetadataUnavailable = "library.metadata-unavailable";

    /// <summary>The requested online metadata provider is unknown.</summary>
    public const string MetadataProviderInvalid = "library.metadata-provider-invalid";

    /// <summary>The online metadata request failed or returned no record.</summary>
    public const string MetadataFailed = "library.metadata-failed";

    /// <summary>A named launch profile does not exist.</summary>
    public const string ProfileNotFound = "library.profile-not-found";

    /// <summary>A profile with this id already exists.</summary>
    public const string ProfileDuplicate = "library.profile-duplicate";

    /// <summary>A game must keep at least one launch profile.</summary>
    public const string ProfileLast = "library.profile-last";

    /// <summary>A profile id is malformed.</summary>
    public const string ProfileInvalid = "library.profile-invalid";

    /// <summary>An export file already exists and <c>--yes</c> was not supplied.</summary>
    public const string ExportConfirmation = "library.export-confirmation";

    /// <summary>An export document is absent, unreadable or has an unsupported schema.</summary>
    public const string ExportInvalid = "library.export-invalid";

    /// <summary>A prefix command was requested for a profile without a prefix.</summary>
    public const string PrefixMissing = "library.prefix-missing";

    /// <summary>The selected runner kind cannot initialize a prefix.</summary>
    public const string PrefixUnsupported = "library.prefix-unsupported";

    /// <summary>The prefix initializer exited non-zero or did not start.</summary>
    public const string PrefixFailed = "library.prefix-failed";

    /// <summary>A supervised launch needs the background daemon.</summary>
    public const string DaemonUnavailable = "library.daemon-unavailable";

    /// <summary>A running launch already holds the game's launch lock.</summary>
    public const string SessionAlreadyRunning = "library.session-already-running";

    /// <summary>The requested session does not exist in the retained history.</summary>
    public const string SessionNotFound = "library.session-not-found";

    /// <summary>The session already ended or was abandoned.</summary>
    public const string SessionNotRunning = "library.session-not-running";

    /// <summary>A one-shot launch was explicit and has no supervised exit or playtime.</summary>
    public const string SessionUntracked = "library.session-untracked";

    /// <summary>A prefix exists but has no wine registry yet.</summary>
    public const string PrefixNotInitialized = "library.prefix-uninitialized";

    /// <summary>An external prefix tool is not installed or not executable.</summary>
    public const string ToolMissing = "library.tool-missing";

    /// <summary>The selected runner cannot run the requested tool.</summary>
    public const string ToolUnsupported = "library.tool-unsupported";

    /// <summary>A prefix tool started but exited non-zero.</summary>
    public const string ToolFailed = "library.tool-failed";
}
