using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library;

/// <summary>Local library use cases exposed to <c>rl library</c>. The module never assumes a
/// store; every entry names its own runner and executable.</summary>
public interface ILibraryOperations : IProductOperations;

/// <summary>Adds one local game recipe.</summary>
[Command("re.product/library.add", Summary = "Add a local game",
    PayloadType = "LocalGameStatus",
    Description =
        "Stores a local launch recipe. The executable is started directly by default; --runner "
        + "names an external runner such as wine, proton, retroarch or a wrapper, and the game "
        + "executable is passed to it as an argument. Nothing is downloaded or installed.",
    Examples = new[]
    {
        "rl library add factorio --name Factorio --executable ~/Games/factorio/bin/x64/factorio",
        "rl library add skyrim --name Skyrim --runner wine --prefix ~/.wine/skyrim --executable ~/Games/skyrim/TESV.exe",
    })]
public sealed class LibraryAddCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryAddInput>(service, "library.add");

/// <summary>Input for adding one local game.</summary>
public sealed record LibraryAddInput(
    [property: Argument("id", help: "Stable lowercase id, such as factorio.")]
    string Id,
    [property: Option("--name", required: true, help: "Display name.")]
    string Name,
    [property: Option("--executable", required: true, help:
        "Game executable path or command name.")]
    string Executable,
    [property: Option("--runner", help:
        "External runner command or path; omit for a direct native start.")]
    string? Runner = null,
    [property: Option("--runner-args", help:
        "Quoted arguments inserted before the game executable, such as 'run' for Proton.")]
    string? RunnerArguments = null,
    [property: Option("--workdir", help: "Working directory; defaults to the executable folder.")]
    string? WorkingDirectory = null,
    [property: Option("--prefix", help:
        "Wine prefix; sets WINEPREFIX for this game and is created by the runner.")]
    string? Prefix = null,
    [property: Option("--args", help: "Quoted game arguments.")]
    string? Arguments = null,
    [property: Option("--env", help:
        "Environment assignments separated by semicolons, such as 'DXVK_HUD=fps;MANGOHUD=1'.")]
    string? Environment = null,
    [property: Option("--logo", help:
        "Local image used as the game's fetch-page logo; missing or invalid images fall back to letters.")]
    string? Logo = null);

/// <summary>Updates one local recipe without deleting it.</summary>
[Command("re.product/library.set", Summary = "Update a local game",
    PayloadType = "LocalGameStatus",
    Description =
        "Updates only the options you pass. --clear removes optional fields; use a comma-separated "
        + "list such as 'env,logo,prefix'. Use 'native' for --runner to return to a direct start.",
    Examples = new[]
    {
        "rl library set factorio --name 'Factorio 2' --logo ~/Pictures/factorio.png",
        "rl library set skyrim --clear args,env",
    })]
public sealed class LibrarySetCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibrarySetInput>(service, "library.set");

/// <summary>Input for updating one local game. Omitted options keep their stored value.</summary>
public sealed record LibrarySetInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--name", help: "New display name.")] string? Name = null,
    [property: Option("--executable", help: "New executable path or command name.")]
    string? Executable = null,
    [property: Option("--runner", help: "New runner; use 'native' for a direct start.")]
    string? Runner = null,
    [property: Option("--runner-args", help: "New arguments inserted before the executable.")]
    string? RunnerArguments = null,
    [property: Option("--workdir", help: "New working directory.")]
    string? WorkingDirectory = null,
    [property: Option("--prefix", help: "New Wine prefix.")] string? Prefix = null,
    [property: Option("--args", help: "New quoted game arguments.")] string? Arguments = null,
    [property: Option("--env", help: "New environment assignments.")] string? Environment = null,
    [property: Option("--logo", help: "New local logo image.")] string? Logo = null,
    [property: Option("--clear", help:
        "Comma-separated optional fields to clear: runner-args, workdir, prefix, args, env, logo.")]
    string? Clear = null);

/// <summary>Lists every local game.</summary>
[Command("re.product/library.list", Summary = "List local games",
    PayloadType = "LocalGameList", Execution = CommandExecution.ReadOnly,
    Examples = new[] { "rl library list" })]
public sealed class LibraryListCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryListInput>(service, "library.list");

/// <summary>Input for the local listing.</summary>
public sealed record LibraryListInput();

/// <summary>Shows one local game's recipe and readiness.</summary>
[Command("re.product/library.status", Summary = "Show a local game",
    PayloadType = "LocalGameStatus", Execution = CommandExecution.ReadOnly,
    Examples = new[] { "rl library status factorio" })]
public sealed class LibraryStatusCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryStatusInput>(service, "library.status");

/// <summary>Input for one local status.</summary>
public sealed record LibraryStatusInput(
    [property: Argument("id", help: "Local game id.")] string Id);

/// <summary>Starts one local game through its configured recipe.</summary>
[Command("re.product/library.play", Summary = "Play a local game",
    PayloadType = "LocalGameActionResult", Execution = CommandExecution.ExternalHandoff,
    Description =
        "Starts the configured executable or runner and returns its process id. The launcher does "
        + "not adopt the game's exit, update it, or track playtime.",
    Examples = new[]
    {
        "rl library play factorio --allow-launch",
        "rl library play skyrim --allow-launch --args '-windowed'",
    })]
public sealed class LibraryPlayCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPlayInput>(service, "library.play");

/// <summary>Input for a local launch.</summary>
public sealed record LibraryPlayInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Flag("--allow-launch", help:
        "Actually start the process; without it the command only describes the request.",
        Effect = ParamEffect.Process)]
    bool AllowLaunch = false,
    [property: Option("--args", help: "Extra quoted game arguments.")]
    string? Arguments = null);

/// <summary>Imports local recipes from another launcher.</summary>
[Command("re.product/library.import", Summary = "Import local games",
    PayloadType = "LibraryImportResult", Execution = CommandExecution.Standard,
    Description =
        "Finds local recipes without changing the source launcher. Lutris imports installed games "
        + "from pga.db and per-game YAML; Steam imports non-Steam shortcuts. Real Steam apps "
        + "already have steam:<id> cards and are not duplicated. Import is additive: an existing "
        + "library id is skipped. Pass --yes to write; without it the command only previews.",
    Examples = new[]
    {
        "rl library import --from lutris",
        "rl library import --from lutris --yes",
        "rl library import --from steam --yes",
    })]
public sealed class LibraryImportCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryImportInput>(service, "library.import");

/// <summary>Input for importing local recipes.</summary>
public sealed record LibraryImportInput(
    [property: Option("--from", required: true, help: "Source: lutris or steam.")]
    string From,
    [property: Flag("--yes", help: "Write the imported recipes; without it only preview.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Removes one local recipe; it does not touch game files.</summary>
[Command("re.product/library.remove", Summary = "Remove a local game",
    PayloadType = "LocalGameActionResult", Execution = CommandExecution.Standard,
    Description = "Deletes the launch recipe only. The game directory and every game file stay.",
    Examples = new[] { "rl library remove factorio --yes" })]
public sealed class LibraryRemoveCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRemoveInput>(service, "library.remove");

/// <summary>Input for removing one local recipe.</summary>
public sealed record LibraryRemoveInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Flag("--yes", help: "Confirm deleting the recipe.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Adds the local library commands to a plugin.</summary>
public static class LibraryCommandRegistration
{
    /// <summary>Registers add, list, status, set, import, play and remove.</summary>
    public static void AddLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<LibraryAddCommand, LibraryAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryListCommand, LibraryListInput, ProductCommandResult>();
        builder.AddCommand<LibraryStatusCommand, LibraryStatusInput, ProductCommandResult>();
        builder.AddCommand<LibrarySetCommand, LibrarySetInput, ProductCommandResult>();
        builder.AddCommand<LibraryImportCommand, LibraryImportInput, ProductCommandResult>();
        builder.AddCommand<LibraryPlayCommand, LibraryPlayInput, ProductCommandResult>();
        builder.AddCommand<LibraryRemoveCommand, LibraryRemoveInput, ProductCommandResult>();
    }
}
