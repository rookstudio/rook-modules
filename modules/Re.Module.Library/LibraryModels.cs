using System.Text.Json.Serialization;

namespace Re.Module.Library;

/// <summary>One local game entry. The launcher owns the recipe and starts the process; the game
/// itself is already installed. Paths are stored as the person entered them, with <c>~</c>
/// expanded, so a missing file stays visible instead of being silently rewritten.</summary>
public sealed record LocalGame(
    string Id,
    string Name,
    string Executable,
    string Runner = "native",
    string? RunnerArguments = null,
    string? WorkingDirectory = null,
    string? Prefix = null,
    string? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    string? LogoPath = null,
    DateTimeOffset? LastLaunchedAt = null,
    int LaunchCount = 0)
{
    private static readonly IReadOnlyDictionary<string, string> EmptyEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The environment actually used at launch; absent means empty.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> EnvironmentOrEmpty =>
        Environment ?? EmptyEnvironment;
}

/// <summary>One row in the local library listing.</summary>
public sealed record LocalGameView(
    string Id,
    string Name,
    string Runner,
    string Executable,
    bool Ready,
    string Summary);

/// <summary>The whole local library listing.</summary>
public sealed record LocalGameList(IReadOnlyList<LocalGameView> Games);

/// <summary>The local facts a status page and a GUI read for one game.</summary>
public sealed record LocalGameStatus(
    string Id,
    string Name,
    string Runner,
    string Executable,
    string? WorkingDirectory,
    string? Prefix,
    string? LogoPath,
    bool LogoFound,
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
    DateTimeOffset? LastLaunchedAt,
    int LaunchCount);

/// <summary>The result of a local launch request. Steam and external stores own their own
/// processes; a local entry starts one process and returns its id without adopting its exit.</summary>
public sealed record LocalGameActionResult(
    bool Accepted,
    bool Preview,
    string Action,
    string Id,
    string? ProcessId,
    string? Command,
    string? ErrorCode,
    string? Error,
    string? Warning,
    string? Next,
    LocalGameStatus? Status);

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

    /// <summary>The requested import source is not <c>steam</c> or <c>lutris</c>.</summary>
    public const string ImportSourceInvalid = "library.import-source-invalid";

    /// <summary>The import source is absent or unreadable.</summary>
    public const string ImportSourceMissing = "library.import-source-missing";

    /// <summary>An import produced no recipes because the source failed.</summary>
    public const string ImportFailed = "library.import-failed";
}
