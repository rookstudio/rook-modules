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
    string? Environment = null);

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
    /// <summary>Registers add, list, status, play and remove.</summary>
    public static void AddLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<LibraryAddCommand, LibraryAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryListCommand, LibraryListInput, ProductCommandResult>();
        builder.AddCommand<LibraryStatusCommand, LibraryStatusInput, ProductCommandResult>();
        builder.AddCommand<LibraryPlayCommand, LibraryPlayInput, ProductCommandResult>();
        builder.AddCommand<LibraryRemoveCommand, LibraryRemoveInput, ProductCommandResult>();
    }
}
