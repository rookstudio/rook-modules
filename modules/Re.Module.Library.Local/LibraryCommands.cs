using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library.Local;

/// <summary>Adds one local game recipe and its first launch profile.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.add", Summary = "Add a local game",
    Description =
        "Stores a local launch recipe and its default profile. The executable is started directly "
        + "by default; --runner names an external runner such as wine, proton, retroarch or a "
        + "wrapper, and the game executable is passed to it as an argument. Nothing is downloaded "
        + "or installed.",
    Examples = new[]
    {
        "rl library add factorio --name Factorio --executable ~/Games/factorio/bin/x64/factorio",
        "rl library add skyrim --name Skyrim --runner wine --prefix ~/.wine/skyrim --executable TESV.exe",
    })]
public sealed class LibraryAddCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryAddInput>(service, "library.add");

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
    [property: Option("--runner-kind", help:
        "native, wine, proton, emulator or custom; inferred from --runner when omitted.")]
    string? RunnerKind = null,
    [property: Option("--runner-id", help:
        "Installed managed runner id; sets --runner and --runner-kind from that record.")]
    string? RunnerId = null,
    [property: Option("--wine-arch", help: "Wine prefix architecture: win64 (default) or win32.")]
    string? WineArch = null,
    [property: Option("--dll-override", help:
        "Semicolon-separated Wine DLL overrides, such as 'd3d11=n;dxgi=b'.")]
    string? DllOverrides = null,
    [property: Option("--wrapper", help:
        "Comma-separated wrapper commands applied in order, such as 'gamemoderun,mangohud'.")]
    string? Wrappers = null,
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
        "Local image used as the game's logo; missing or invalid images fall back to letters.")]
    string? Logo = null,
    [property: Option("--cover", help: "Local cover image.")]
    string? Cover = null,
    [property: Option("--banner", help: "Local banner image.")]
    string? Banner = null,
    [property: Option("--hero", help: "Local hero image.")]
    string? Hero = null,
    [property: Option("--icon", help: "Local square icon.")]
    string? Icon = null,
    [property: Option("--sort-name", help: "Name used for sorting; defaults to the display name.")]
    string? SortName = null,
    [property: Option("--year", help: "Release year.")]
    int? Year = null,
    [property: Option("--developer", help: "Developer name.")]
    string? Developer = null,
    [property: Option("--publisher", help: "Publisher name.")]
    string? Publisher = null,
    [property: Option("--platform", help: "Platform, such as Linux, Windows or SNES.")]
    string? Platform = null,
    [property: Option("--genre", help: "Comma-separated genres.")]
    string? Genres = null,
    [property: Option("--description", help: "Short description.")]
    string? Description = null,
    [property: Option("--category", help: "Comma-separated categories.")]
    string? Categories = null,
    [property: Option("--tag", help: "Comma-separated tags.")]
    string? Tags = null,
    [property: Option("--notes", help: "Free-form notes.")]
    string? Notes = null,
    [property: Flag("--favorite", help: "Mark the game as a favorite.")]
    bool Favorite = false,
    [property: Flag("--hidden", help: "Hide the game from the default listing.")]
    bool Hidden = false);

/// <summary>Updates one local game without deleting it.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.set", Summary = "Update a local game",
    Description =
        "Updates only the options you pass. --clear removes optional fields; use a comma-separated "
        + "list such as 'env,logo,prefix'. Launch options change the default profile; use "
        + "'rl library profile set' for a named profile.",
    Examples = new[]
    {
        "rl library set factorio --name 'Factorio 2' --logo ~/Pictures/factorio.png",
        "rl library set factorio --favorite --year 2020 --developer Wube",
        "rl library set factorio --clear args,env",
    })]
public sealed class LibrarySetCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibrarySetInput>(service, "library.set");

/// <summary>Input for updating one local game. Omitted options keep their stored value.</summary>
public sealed record LibrarySetInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--name", help: "New display name.")] string? Name = null,
    [property: Option("--sort-name", help: "New sort name.")] string? SortName = null,
    [property: Option("--executable", help: "New executable path or command name.")]
    string? Executable = null,
    [property: Option("--runner", help: "New runner; use 'native' for a direct start.")]
    string? Runner = null,
    [property: Option("--runner-kind", help: "New runner kind.")] string? RunnerKind = null,
    [property: Option("--runner-id", help: "New installed managed runner id.")]
    string? RunnerId = null,
    [property: Option("--wine-arch", help: "New Wine architecture: win64 or win32.")]
    string? WineArch = null,
    [property: Option("--dll-override", help: "New semicolon-separated DLL overrides.")]
    string? DllOverrides = null,
    [property: Option("--wrapper", help: "New comma-separated wrapper commands.")]
    string? Wrappers = null,
    [property: Option("--runner-args", help: "New arguments inserted before the executable.")]
    string? RunnerArguments = null,
    [property: Option("--workdir", help: "New working directory.")]
    string? WorkingDirectory = null,
    [property: Option("--prefix", help: "New Wine prefix.")] string? Prefix = null,
    [property: Option("--args", help: "New quoted game arguments.")] string? Arguments = null,
    [property: Option("--env", help: "New environment assignments.")] string? Environment = null,
    [property: Option("--logo", help: "New local logo image.")] string? Logo = null,
    [property: Option("--cover", help: "New local cover image.")] string? Cover = null,
    [property: Option("--banner", help: "New local banner image.")] string? Banner = null,
    [property: Option("--hero", help: "New local hero image.")] string? Hero = null,
    [property: Option("--icon", help: "New local square icon.")] string? Icon = null,
    [property: Option("--year", help: "New release year.")] int? Year = null,
    [property: Option("--developer", help: "New developer.")] string? Developer = null,
    [property: Option("--publisher", help: "New publisher.")] string? Publisher = null,
    [property: Option("--platform", help: "New platform.")] string? Platform = null,
    [property: Option("--genre", help: "New comma-separated genres.")] string? Genres = null,
    [property: Option("--description", help: "New description.")] string? Description = null,
    [property: Option("--category", help: "New comma-separated categories.")]
    string? Categories = null,
    [property: Option("--tag", help: "New comma-separated tags.")] string? Tags = null,
    [property: Option("--notes", help: "New notes.")] string? Notes = null,
    [property: Flag("--favorite", help: "Mark as favorite.")] bool Favorite = false,
    [property: Flag("--no-favorite", help: "Clear the favorite mark.")] bool NoFavorite = false,
    [property: Flag("--hidden", help: "Hide from the default listing.")] bool Hidden = false,
    [property: Flag("--no-hidden", help: "Show in the default listing.")] bool NoHidden = false,
    [property: Option("--clear", help:
        "Comma-separated optional fields to clear: sort-name, year, developer, publisher, platform, "
        + "genre, description, categories, tags, notes, logo, cover, banner, hero, icon, wine-arch, "
        + "dll-override, wrapper, runner-args, workdir, prefix, args or env.")]
    string? Clear = null);

/// <summary>Shows one local game's metadata, profiles and readiness.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.status", Summary = "Show a local game", Execution = CommandExecution.ReadOnly,
    Examples = new[]
    {
        "rl library status factorio",
        "rl library status factorio --profile modded",
    })]
public sealed class LibraryStatusCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryStatusInput>(service, "library.status");

/// <summary>Input for one local status.</summary>
public sealed record LibraryStatusInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null);

/// <summary>Adds a named launch profile to a game.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.profile.add", Summary = "Add a launch profile",
    Description = "Adds an alternate executable, runner, prefix or argument set to one game.",
    Examples = new[]
    {
        "rl library profile add factorio modded --name Modded --executable bin/x64/factorio --args '-m mods'",
    })]
public sealed class LibraryProfileAddCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryProfileAddInput>(service, "library.profile.add");

/// <summary>Input for adding a launch profile.</summary>
public sealed record LibraryProfileAddInput(
    [property: Argument("id", help: "Local game id.")] string GameId,
    [property: Argument("profile", help: "New profile id, such as modded.")] string ProfileId,
    [property: Option("--name", required: true, help: "Human name for the profile.")]
    string Name,
    [property: Option("--executable", required: true, help: "Game executable for this profile.")]
    string Executable,
    [property: Option("--runner", help: "Runner command or path; omit for native.")]
    string? Runner = null,
    [property: Option("--runner-kind", help: "native, wine, proton, emulator or custom.")]
    string? RunnerKind = null,
    [property: Option("--runner-id", help: "Installed managed runner id.")]
    string? RunnerId = null,
    [property: Option("--wine-arch", help: "Wine architecture: win64 or win32.")]
    string? WineArch = null,
    [property: Option("--dll-override", help: "Semicolon-separated DLL overrides.")]
    string? DllOverrides = null,
    [property: Option("--wrapper", help: "Comma-separated wrapper commands.")]
    string? Wrappers = null,
    [property: Option("--runner-args", help: "Runner arguments before the executable.")]
    string? RunnerArguments = null,
    [property: Option("--workdir", help: "Working directory.")] string? WorkingDirectory = null,
    [property: Option("--prefix", help: "Wine prefix.")] string? Prefix = null,
    [property: Option("--args", help: "Game arguments.")] string? Arguments = null,
    [property: Option("--env", help: "Semicolon-separated environment assignments.")]
    string? Environment = null,
    [property: Flag("--default", help: "Make this the default profile.")] bool Default = false);

/// <summary>Updates a named launch profile.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.profile.set", Summary = "Update a launch profile",
    Description = "Updates only the profile options you pass; --clear removes optional fields.",
    Examples = new[]
    {
        "rl library profile set factorio modded --args '-m mods'",
        "rl library profile set factorio modded --clear prefix,env",
    })]
public sealed class LibraryProfileSetCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryProfileSetInput>(service, "library.profile.set");

/// <summary>Input for updating a launch profile.</summary>
public sealed record LibraryProfileSetInput(
    [property: Argument("id", help: "Local game id.")] string GameId,
    [property: Argument("profile", help: "Profile id.")] string ProfileId,
    [property: Option("--name", help: "New profile name.")] string? Name = null,
    [property: Option("--executable", help: "New executable.")] string? Executable = null,
    [property: Option("--runner", help: "New runner; use 'native' for a direct start.")]
    string? Runner = null,
    [property: Option("--runner-kind", help: "New runner kind.")] string? RunnerKind = null,
    [property: Option("--runner-id", help: "New installed managed runner id.")]
    string? RunnerId = null,
    [property: Option("--wine-arch", help: "New Wine architecture: win64 or win32.")]
    string? WineArch = null,
    [property: Option("--dll-override", help: "New semicolon-separated DLL overrides.")]
    string? DllOverrides = null,
    [property: Option("--wrapper", help: "New comma-separated wrapper commands.")]
    string? Wrappers = null,
    [property: Option("--runner-args", help: "New runner arguments.")]
    string? RunnerArguments = null,
    [property: Option("--workdir", help: "New working directory.")] string? WorkingDirectory = null,
    [property: Option("--prefix", help: "New Wine prefix.")] string? Prefix = null,
    [property: Option("--args", help: "New game arguments.")] string? Arguments = null,
    [property: Option("--env", help: "New environment assignments.")] string? Environment = null,
    [property: Option("--clear", help:
        "Comma-separated optional fields to clear: wine-arch, dll-override, wrapper, runner-id, "
        + "runner-args, workdir, prefix, args or env.")]
    string? Clear = null);

/// <summary>Removes one named launch profile.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.profile.remove", Summary = "Remove a launch profile", Execution = CommandExecution.Standard,
    Description = "Removes only the profile; the game and its files stay.",
    Examples = new[] { "rl library profile remove factorio modded --yes" })]
public sealed class LibraryProfileRemoveCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryProfileRemoveInput>(
        service, "library.profile.remove");

/// <summary>Input for removing a launch profile.</summary>
public sealed record LibraryProfileRemoveInput(
    [property: Argument("id", help: "Local game id.")] string GameId,
    [property: Argument("profile", help: "Profile id.")] string ProfileId,
    [property: Flag("--yes", help: "Confirm deleting the profile.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Makes one launch profile the default.</summary>
[Payload(typeof(LocalGameStatus))]
[Command("re.product/library.profile.use", Summary = "Select the default launch profile", Execution = CommandExecution.Standard,
    Examples = new[] { "rl library profile use factorio modded" })]
public sealed class LibraryProfileUseCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryProfileUseInput>(
        service, "library.profile.use");

/// <summary>Input for selecting the default profile.</summary>
public sealed record LibraryProfileUseInput(
    [property: Argument("id", help: "Local game id.")] string GameId,
    [property: Argument("profile", help: "Profile id to make default.")] string ProfileId);

/// <summary>Exports the library as a portable JSON document.</summary>
[Payload(typeof(LibraryExport))]
[Command("re.product/library.export", Summary = "Export the local library", Execution = CommandExecution.Standard,
    Description =
        "Writes recipes, metadata, artwork paths and play stats to one JSON file. Game files and "
        + "prefixes are not included. An existing file needs --yes.",
    Examples = new[] { "rl library export --output ~/rook-library.json" })]
public sealed class LibraryExportCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryExportInput>(service, "library.export");

/// <summary>Input for exporting the library.</summary>
public sealed record LibraryExportInput(
    [property: Option("--output", required: true, help: "Destination JSON file.")]
    string Output,
    [property: Flag("--yes", help: "Overwrite an existing file.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Removes one local recipe; it does not touch game files.</summary>
[Payload(typeof(LocalGameActionResult))]
[Command("re.product/library.remove", Summary = "Remove a local game", Execution = CommandExecution.Standard,
    Description = "Deletes the launch recipe only. The game directory and every game file stay.",
    Examples = new[] { "rl library remove factorio --yes" })]
public sealed class LibraryRemoveCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryRemoveInput>(service, "library.remove");

/// <summary>Input for removing one local recipe.</summary>
public sealed record LibraryRemoveInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Flag("--yes", help: "Confirm deleting the recipe.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Discovers installed games from platform application entries, shortcuts or explicit
/// executable roots.</summary>
[Payload(typeof(LibraryScanResult))]
[Command("re.product/library.scan", Summary = "Discover installed games", Execution = CommandExecution.Standard,
    Description =
        "Reads native application entries on the host: freedesktop Game entries on Linux, "
        + "Start Menu .lnk shortcuts on Windows and /Applications .app bundles on macOS. "
        + "`--from executables --root DIR` walks explicit folders for Windows .exe, Linux "
        + "executables and macOS .app bundles. It previews one direct recipe per candidate; no "
        + "process is started and nothing is written until the command is re-run with --yes. "
        + "Existing source entries and ids are skipped. Automatic shortcut scanning keeps only "
        + "targets under game-looking folders; automatic /Applications scanning keeps bundles "
        + "whose LSApplicationCategoryType names games. An explicit --root previews every valid "
        + "candidate so the caller decides.",
    Examples = new[]
    {
        "rl library scan",
        "rl library scan --from desktop --yes",
        "rl library scan --from start-menu",
        "rl library scan --from applications --yes",
        "rl library scan --from executables --root ~/Games",
        "rl library scan --from executables --root C:\\Games --depth 3 --yes",
    })]
public sealed class LibraryScanCommand(ILocalLibraryOperations service)
    : ProductCommand<ILocalLibraryOperations, LibraryScanInput>(service, "library.scan");

/// <summary>Input for one read-only-by-default discovery pass.</summary>
public sealed record LibraryScanInput(
    [property: Option("--from", help:
        "auto, desktop, start-menu, applications or executables; auto picks the host's native "
        + "source.")]
    string From = "auto",
    [property: Option("--root", help:
        "Comma-separated source directories or explicit executable roots. Native sources use "
        + "their platform defaults when omitted.")]
    string? Root = null,
    [property: Option("--depth", help:
        "Recursion depth for shortcut, application and executable roots, 1-8; default 2.")]
    int Depth = 2,
    [property: Flag("--yes", help: "Write the discovered recipes; without it only preview.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Adds the local-recipe commands to a plugin.</summary>
public static class LocalLibraryCommandRegistration
{
    /// <summary>Registers the discovery, game, profile and export surface.</summary>
    public static void AddLocalLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<LibraryAddCommand, LibraryAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryScanCommand, LibraryScanInput, ProductCommandResult>();
        builder.AddCommand<LibraryStatusCommand, LibraryStatusInput, ProductCommandResult>();
        builder.AddCommand<LibrarySetCommand, LibrarySetInput, ProductCommandResult>();
        builder.AddCommand<LibraryProfileAddCommand, LibraryProfileAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryProfileSetCommand, LibraryProfileSetInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryProfileRemoveCommand, LibraryProfileRemoveInput, ProductCommandResult>();
        builder.AddCommand<LibraryProfileUseCommand, LibraryProfileUseInput, ProductCommandResult>();
        builder.AddCommand<LibraryExportCommand, LibraryExportInput, ProductCommandResult>();
        builder.AddCommand<LibraryRemoveCommand, LibraryRemoveInput, ProductCommandResult>();
    }
}
