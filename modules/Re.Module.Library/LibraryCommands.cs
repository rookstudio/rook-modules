using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library;

/// <summary>Unified library use cases exposed to <c>rl library</c>. The core never assumes a
/// game or a store; it reads the platform registry and routes play to the owning module.</summary>
public interface ILibraryOperations : IProductOperations;

/// <summary>Lists every game and local recipe through one unified row.</summary>
[Payload(typeof(LibraryEntryList))]
[Command("re.product/library.list", Summary = "List the game library", Execution = CommandExecution.ReadOnly,
    Description =
        "Lists every platform game contribution and every local recipe. Hidden entries are "
        + "excluded unless --include-hidden is passed. Filters are case-insensitive.",
    Examples = new[]
    {
        "rl library list",
        "rl library list --query minecraft --favorite --sort last-played",
        "rl library list --include-hidden --json",
    })]
public sealed class LibraryListCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryListInput>(service, "library.list");

/// <summary>Input for the unified listing.</summary>
public sealed record LibraryListInput(
    [property: Option("--query", help: "Case-insensitive text over id, name and summary.")]
    string? Query = null,
    [property: Option("--category", help: "Only entries in this category.")]
    string? Category = null,
    [property: Option("--tag", help: "Only entries with this tag.")] string? Tag = null,
    [property: Option("--genre", help: "Only entries with this genre.")] string? Genre = null,
    [property: Option("--platform", help: "Only this platform.")] string? Platform = null,
    [property: Option("--runner", help: "Only entries whose default profile uses this runner.")]
    string? Runner = null,
    [property: Option("--runner-kind", help: "Only entries whose default profile uses this kind.")]
    string? RunnerKind = null,
    [property: Flag("--favorite", help: "Only favorites.")] bool Favorite = false,
    [property: Flag("--hidden", help: "Only hidden entries.")] bool Hidden = false,
    [property: Flag("--include-hidden", help: "Include hidden entries in the result.")]
    bool IncludeHidden = false,
    [property: Option("--sort", help: "name, added, last-played, playtime or year; default name.")]
    string? Sort = null,
    [property: Flag("--descending", help: "Reverse the selected sort.")] bool Descending = false,
    [property: Flag("--refresh", help: "Bypass the short catalog cache.")] bool Refresh = false,
    [property: Option("--limit", help: "Maximum rows to return.")] int? Limit = null);

/// <summary>Shows any platform game or local recipe through one unified row.</summary>
[Payload(typeof(LibraryEntryDetail))]
[Command("re.product/library.show", Summary = "Show a library entry", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads the platform game contribution by its stable id, or a local recipe by its short "
        + "id. The row carries readiness, targets, capabilities and the user overlay.",
    Examples = new[]
    {
        "rl library show minecraft",
        "rl library show library:factorio",
        "rl library show factorio --json",
    })]
public sealed class LibraryShowCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryShowInput>(service, "library.show");

/// <summary>Input for one unified library entry.</summary>
public sealed record LibraryShowInput(
    [property: Argument("id", help: "Full game id or a local recipe's short id.")]
    string Id);

/// <summary>Adjusts the user-owned overlay of any library entry.</summary>
[Payload(typeof(LibraryEntryDetail))]
[Command("re.product/library.organize", Summary = "Organize a library entry", Execution = CommandExecution.Standard,
    Description =
        "Updates favorite, hidden, sort name, categories, tags, notes or custom artwork for any "
        + "game or local recipe. The overlay is keyed by the platform game id and never changes "
        + "the contribution's own state.",
    Examples = new[]
    {
        "rl library organize minecraft --favorite",
        "rl library organize factorio --categories sim,builder --tags favorite",
        "rl library organize minecraft --clear-notes",
    })]
public sealed class LibraryOrganizeCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryOrganizeInput>(service, "library.organize");

/// <summary>Input for the user overlay. Omitted fields keep their stored value.</summary>
public sealed record LibraryOrganizeInput(
    [property: Argument("id", help: "Full game id or a local recipe's short id.")]
    string Id,
    [property: Flag("--favorite", help: "Mark as favorite.")] bool Favorite = false,
    [property: Flag("--no-favorite", help: "Clear the favorite mark.")] bool NoFavorite = false,
    [property: Flag("--hidden", help: "Hide from the default listing.")] bool Hidden = false,
    [property: Flag("--no-hidden", help: "Show in the default listing.")] bool NoHidden = false,
    [property: Option("--sort-name", help: "Custom sort key.")] string? SortName = null,
    [property: Flag("--clear-sort-name", help: "Remove the custom sort key.")]
    bool ClearSortName = false,
    [property: Option("--categories", help: "Comma-separated categories; replaces the set.")]
    string? Categories = null,
    [property: Flag("--clear-categories", help: "Remove every category.")]
    bool ClearCategories = false,
    [property: Option("--tags", help: "Comma-separated tags; replaces the set.")]
    string? Tags = null,
    [property: Flag("--clear-tags", help: "Remove every tag.")] bool ClearTags = false,
    [property: Option("--notes", help: "Free-form notes.")] string? Notes = null,
    [property: Flag("--clear-notes", help: "Remove the notes.")] bool ClearNotes = false,
    [property: Option("--logo", help: "Local logo image path.")] string? Logo = null,
    [property: Option("--cover", help: "Local cover image path.")] string? Cover = null,
    [property: Option("--banner", help: "Local banner image path.")] string? Banner = null,
    [property: Option("--hero", help: "Local hero image path.")] string? Hero = null,
    [property: Option("--icon", help: "Local square icon path.")] string? Icon = null,
    [property: Flag("--clear-artwork", help: "Remove custom artwork.")] bool ClearArtwork = false);

/// <summary>Plays one entry through the platform launch workflow or the owning game command.</summary>
[Payload(typeof(LibraryLaunchResult))]
[Command("re.product/library.play", Summary = "Play a library entry", Execution = CommandExecution.LongRunning,
    Description =
        "Preview or launch the selected game target through the shared launch workflow. "
        + "Switching profiles or deploying content also requires --allow-write. Games with "
        + "dedicated account or setup flows provide their own next command.",
    Examples = new[]
    {
        "rl library play factorio",
        "rl library play factorio --target modded --allow-launch",
        "rl library play minecraft",
    })]
public sealed class LibraryPlayCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPlayInput>(service, "library.play");

/// <summary>Input for a unified play request.</summary>
public sealed record LibraryPlayInput(
    [property: Argument("id", help: "Game id or local recipe id.")] string Id,
    [property: Option("--target", help: "Launch target id from 'rl targets list'; defaults to the active target.")]
    string? Profile = null,
    [property: Flag("--allow-launch", help:
        "Actually start the process; without it the command only describes the request.",
        Effect = ParamEffect.Process)]
    bool AllowLaunch = false,
    [property: Option("--args", help:
        "Deprecated for the unified command; edit the recipe profile instead.")]
    string? Arguments = null,
    [property: Flag("--background", help:
        "Start detached and return once the OS accepted the process.")]
    bool Background = false,
    [property: Flag("--untracked", help:
        "Deprecated alias for --background; playtime is still recorded by the platform.")]
    bool Untracked = false,
    [property: Flag("--allow-write", help: "Allow selection and content deployment for this launch.",
        Effect = ParamEffect.Write)]
    bool AllowWrite = false);

/// <summary>Lists running platform game sessions.</summary>
[Payload(typeof(LibrarySessionList))]
[Command("re.product/library.running", Summary = "List running game sessions", Execution = CommandExecution.ReadOnly,
    Description = "Shows live sessions from the platform play-time ledger.",
    Examples = new[] { "rl library running", "rl library running --json" })]
public sealed class LibraryRunningCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunningInput>(service, "library.running");

/// <summary>Input for running session discovery.</summary>
public sealed record LibraryRunningInput();

/// <summary>Lists retained platform session history.</summary>
[Payload(typeof(LibrarySessionList))]
[Command("re.product/library.sessions", Summary = "List game session history", Execution = CommandExecution.ReadOnly,
    Description =
        "Shows running and finished sessions from the platform play-time ledger, including exit "
        + "code and playtime.",
    Examples = new[] { "rl library sessions", "rl library sessions --game factorio" })]
public sealed class LibrarySessionsCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibrarySessionsInput>(service, "library.sessions");

/// <summary>Input for session history.</summary>
public sealed record LibrarySessionsInput(
    [property: Option("--game", help: "Only sessions for one game id.")] string? Game = null);

/// <summary>Stops a durable managed session through the platform ledger.</summary>
[Payload(typeof(LibrarySessionActionResult))]
[Command("re.product/library.stop", Summary = "Stop a game session", Execution = CommandExecution.Standard,
    Description =
        "Requests cancellation of a session owned by the platform's durable managed-process "
        + "host. A supervised launch exits with the command that started it. --yes is required.",
    Examples = new[]
    {
        "rl library stop factorio --yes",
        "rl library stop factorio --session process:library:recipe:factorio:... --yes",
    })]
public sealed class LibraryStopCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryStopInput>(service, "library.stop");

/// <summary>Input for stopping a session.</summary>
public sealed record LibraryStopInput(
    [property: Argument("id", help: "Game id or local recipe id.")] string Id,
    [property: Option("--session", help: "Exact session id; defaults to every running session.")]
    string? Session = null,
    [property: Flag("--yes", help: "Actually request cancellation.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Adds the core library commands to a plugin.</summary>
public static class LibraryCommandRegistration
{
    /// <summary>Registers the unified browse, organize and play surface.</summary>
    public static void AddLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<LibraryListCommand, LibraryListInput, ProductCommandResult>();
        builder.AddCommand<LibraryShowCommand, LibraryShowInput, ProductCommandResult>();
        builder.AddCommand<LibraryOrganizeCommand, LibraryOrganizeInput, ProductCommandResult>();
        builder.AddCommand<LibraryPlayCommand, LibraryPlayInput, ProductCommandResult>();
        builder.AddCommand<LibraryRunningCommand, LibraryRunningInput, ProductCommandResult>();
        builder.AddCommand<LibrarySessionsCommand, LibrarySessionsInput, ProductCommandResult>();
        builder.AddCommand<LibraryStopCommand, LibraryStopInput, ProductCommandResult>();
        builder.AddLibraryCollectionCommands();
    }
}
