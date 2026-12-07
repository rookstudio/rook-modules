using Re.Abi;
using Re.Contracts.Commands;
using Re.Product;

namespace Re.Module.Library;

/// <summary>Local library use cases exposed to <c>rl library</c>. The module never assumes a
/// store; every entry names its own launch profiles and executable.</summary>
public interface ILibraryOperations : IProductOperations;

/// <summary>Adds one local game recipe and its first launch profile.</summary>
[Command("re.product/library.add", Summary = "Add a local game",
    PayloadType = "LocalGameStatus",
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
[Command("re.product/library.set", Summary = "Update a local game",
    PayloadType = "LocalGameStatus",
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
public sealed class LibrarySetCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibrarySetInput>(service, "library.set");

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

/// <summary>Lists local games with optional filters.</summary>
[Command("re.product/library.list", Summary = "List local games",
    PayloadType = "LocalGameList", Execution = CommandExecution.ReadOnly,
    Description =
        "Lists non-hidden games by default. Filters are case-insensitive; categories, tags and "
        + "genres accept one value. Hidden games are excluded unless --include-hidden is passed.",
    Examples = new[]
    {
        "rl library list",
        "rl library list --query factorio --category sim --favorite --sort last-played",
        "rl library list --include-hidden --json",
    })]
public sealed class LibraryListCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryListInput>(service, "library.list");

/// <summary>Input for the local listing.</summary>
public sealed record LibraryListInput(
    [property: Option("--query", help: "Case-insensitive text over id, name and description.")]
    string? Query = null,
    [property: Option("--category", help: "Only games in this category.")]
    string? Category = null,
    [property: Option("--tag", help: "Only games with this tag.")] string? Tag = null,
    [property: Option("--genre", help: "Only games with this genre.")] string? Genre = null,
    [property: Option("--platform", help: "Only this platform.")] string? Platform = null,
    [property: Option("--runner", help: "Only games whose default profile uses this runner.")]
    string? Runner = null,
    [property: Option("--runner-kind", help: "Only games whose default profile uses this kind.")]
    string? RunnerKind = null,
    [property: Flag("--favorite", help: "Only favorites.")] bool Favorite = false,
    [property: Flag("--hidden", help: "Only hidden games.")] bool Hidden = false,
    [property: Flag("--include-hidden", help: "Include hidden games in the result.")]
    bool IncludeHidden = false,
    [property: Option("--sort", help: "name, added, last-played, playtime or year; default name.")]
    string? Sort = null,
    [property: Flag("--descending", help: "Reverse the selected sort.")] bool Descending = false,
    [property: Option("--limit", help: "Maximum rows to return.")] int? Limit = null);

/// <summary>Shows one local game's metadata, profiles and readiness.</summary>
[Command("re.product/library.status", Summary = "Show a local game",
    PayloadType = "LocalGameStatus", Execution = CommandExecution.ReadOnly,
    Examples = new[]
    {
        "rl library status factorio",
        "rl library status factorio --profile modded",
    })]
public sealed class LibraryStatusCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryStatusInput>(service, "library.status");

/// <summary>Input for one local status.</summary>
public sealed record LibraryStatusInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null);

/// <summary>Starts one local game through its configured recipe.</summary>
[Command("re.product/library.play", Summary = "Play a local game",
    PayloadType = "LocalGameActionResult", Execution = CommandExecution.LongRunning,
    Description =
        "Submits the selected profile to the background daemon, which owns the process, reports "
        + "its exit and records playtime. Start the daemon first. --background returns after the "
        + "submit; --untracked is the explicit one-shot fallback without exit or playtime.",
    Examples = new[]
    {
        "rl library play factorio",
        "rl library play factorio --profile modded --allow-launch",
        "rl library play factorio --allow-launch --background",
        "rl library play factorio --allow-launch --untracked",
    })]
public sealed class LibraryPlayCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPlayInput>(service, "library.play");

/// <summary>Input for a local launch.</summary>
public sealed record LibraryPlayInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--allow-launch", help:
        "Actually start the process; without it the command only describes the request.",
        Effect = ParamEffect.Process)]
    bool AllowLaunch = false,
    [property: Option("--args", help: "Extra quoted game arguments.")]
    string? Arguments = null,
    [property: Flag("--background", help:
        "Submit to the daemon and return after acknowledgement; attach later with 'rl attach'.")]
    bool Background = false,
    [property: Flag("--untracked", help:
        "Explicit one-shot fallback: start outside the daemon; exit and playtime are not tracked.",
        Effect = ParamEffect.Process)]
    bool Untracked = false);

/// <summary>Lists supervised game sessions that are still running.</summary>
[Command("re.product/library.running", Summary = "List running game sessions",
    PayloadType = "LibrarySessionList", Execution = CommandExecution.ReadOnly,
    Description =
        "Shows supervised launches currently owned by the background daemon. One-shot launches "
        + "started with --untracked are deliberately absent.",
    Examples = new[] { "rl library running", "rl library running --json" })]
public sealed class LibraryRunningCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunningInput>(service, "library.running");

/// <summary>Input for running session discovery.</summary>
public sealed record LibraryRunningInput();

/// <summary>Lists retained supervised session history.</summary>
[Command("re.product/library.sessions", Summary = "List game session history",
    PayloadType = "LibrarySessionList", Execution = CommandExecution.ReadOnly,
    Description =
        "Shows running and finished supervised sessions, including exit code and playtime. "
        + "History is bounded; one-shot launches are not recorded.",
    Examples = new[] { "rl library sessions", "rl library sessions --game skyrim" })]
public sealed class LibrarySessionsCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibrarySessionsInput>(service, "library.sessions");

/// <summary>Input for session history.</summary>
public sealed record LibrarySessionsInput(
    [property: Option("--game", help: "Only sessions for one local game id.")]
    string? Game = null);

/// <summary>Stops a supervised launch through the daemon.</summary>
[Command("re.product/library.stop", Summary = "Stop a supervised game session",
    PayloadType = "LibrarySessionActionResult", Execution = CommandExecution.Standard,
    Description =
        "Requests cancellation of a running daemon-owned launch. One-shot --untracked launches "
        + "cannot be stopped here; use the process's own control surface. --yes is required.",
    Examples = new[]
    {
        "rl library stop skyrim --yes",
        "rl library stop skyrim --session library:play:skyrim:... --yes",
    })]
public sealed class LibraryStopCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryStopInput>(service, "library.stop");

/// <summary>Input for stopping a session.</summary>
public sealed record LibraryStopInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--session", help: "Exact session id; defaults to every running session.")]
    string? Session = null,
    [property: Flag("--yes", help: "Actually request cancellation.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Adds a named launch profile to a game.</summary>
[Command("re.product/library.profile.add", Summary = "Add a launch profile",
    PayloadType = "LocalGameStatus",
    Description = "Adds an alternate executable, runner, prefix or argument set to one game.",
    Examples = new[]
    {
        "rl library profile add factorio modded --name Modded --executable bin/x64/factorio --args '-m mods'",
    })]
public sealed class LibraryProfileAddCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryProfileAddInput>(service, "library.profile.add");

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
[Command("re.product/library.profile.set", Summary = "Update a launch profile",
    PayloadType = "LocalGameStatus",
    Description = "Updates only the profile options you pass; --clear removes optional fields.",
    Examples = new[]
    {
        "rl library profile set factorio modded --args '-m mods'",
        "rl library profile set factorio modded --clear prefix,env",
    })]
public sealed class LibraryProfileSetCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryProfileSetInput>(service, "library.profile.set");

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
[Command("re.product/library.profile.remove", Summary = "Remove a launch profile",
    PayloadType = "LocalGameStatus", Execution = CommandExecution.Standard,
    Description = "Removes only the profile; the game and its files stay.",
    Examples = new[] { "rl library profile remove factorio modded --yes" })]
public sealed class LibraryProfileRemoveCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryProfileRemoveInput>(
        service, "library.profile.remove");

/// <summary>Input for removing a launch profile.</summary>
public sealed record LibraryProfileRemoveInput(
    [property: Argument("id", help: "Local game id.")] string GameId,
    [property: Argument("profile", help: "Profile id.")] string ProfileId,
    [property: Flag("--yes", help: "Confirm deleting the profile.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Makes one launch profile the default.</summary>
[Command("re.product/library.profile.use", Summary = "Select the default launch profile",
    PayloadType = "LocalGameStatus", Execution = CommandExecution.Standard,
    Examples = new[] { "rl library profile use factorio modded" })]
public sealed class LibraryProfileUseCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryProfileUseInput>(
        service, "library.profile.use");

/// <summary>Input for selecting the default profile.</summary>
public sealed record LibraryProfileUseInput(
    [property: Argument("id", help: "Local game id.")] string GameId,
    [property: Argument("profile", help: "Profile id to make default.")] string ProfileId);

/// <summary>Lists runners discovered on this machine.</summary>
[Command("re.product/library.runner.list", Summary = "List discovered runners",
    PayloadType = "LibraryRunnerList", Execution = CommandExecution.ReadOnly,
    Description =
        "Reports system Wine, Steam Proton, Lutris Wine and common wrappers/emulators found on "
        + "PATH. Discovery only stats files; it never starts or downloads a runner.",
    Examples = new[] { "rl library runner list", "rl library runner list --json" })]
public sealed class LibraryRunnerListCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunnerListInput>(service, "library.runner.list");

/// <summary>Input for runner discovery.</summary>
public sealed record LibraryRunnerListInput();

/// <summary>Lists the pinned runner catalog.</summary>
[Command("re.product/library.runner.catalog", Summary = "List runner catalog",
    PayloadType = "RunnerCatalog", Execution = CommandExecution.ReadOnly,
    Description = "Shows the Wine-GE/Proton-GE offers pinned to this module build.",
    Examples = new[] { "rl library runner catalog", "rl library runner catalog --json" })]
public sealed class LibraryRunnerCatalogCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunnerCatalogInput>(
        service, "library.runner.catalog");

/// <summary>Input for the runner catalog.</summary>
public sealed record LibraryRunnerCatalogInput();

/// <summary>Checks or applies catalog updates for managed runners.</summary>
[Command("re.product/library.runner.update", Summary = "Update managed runners",
    PayloadType = "RunnerUpdateResult", Execution = CommandExecution.Standard,
    Description =
        "Compares installed managed runners with the pinned catalog. --check reports only; "
        + "--all updates every matching runner, --id one runner. Applying needs --yes.",
    Examples = new[]
    {
        "rl library runner update --all --check",
        "rl library runner update --id proton-ge-11-16 --yes",
    })]
public sealed class LibraryRunnerUpdateCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunnerUpdateInput>(
        service, "library.runner.update");

/// <summary>Input for a runner update check or apply.</summary>
public sealed record LibraryRunnerUpdateInput(
    [property: Option("--id", help: "Managed runner id to update.")]
    string? Id = null,
    [property: Flag("--all", help: "Update every installed managed runner.")]
    bool All = false,
    [property: Flag("--check", help: "Only report; never download or write.")]
    bool Check = false,
    [property: Flag("--yes", help: "Apply the update.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Downloads and installs a managed Wine or Proton runner.</summary>
[Command("re.product/library.runner.install", Summary = "Install a managed runner",
    PayloadType = "ManagedRunnerActionResult", Execution = CommandExecution.Standard,
    Description =
        "Installs a pinned catalog entry by id, or a custom archive with --url plus exactly one "
        + "of --sha256/--sha512. The archive is extracted under the managed runner root and the "
        + "record is written only after the executable is found. Without --yes only previews.",
    Examples = new[]
    {
        "rl library runner install wine-ge-8-26 --yes",
        "rl library runner install custom-wine --kind wine --url https://example/wine.tar.xz --sha256 <64 hex> --yes",
    })]
public sealed class LibraryRunnerInstallCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunnerInstallInput>(
        service, "library.runner.install");

/// <summary>Input for installing a managed runner.</summary>
public sealed record LibraryRunnerInstallInput(
    [property: Argument("id", help: "Catalog id or a custom managed runner id.")]
    string Id,
    [property: Option("--kind", help: "wine or proton; required for a custom URL.")]
    string? Kind = null,
    [property: Option("--url", help: "Archive URL; omit to use the pinned catalog entry.")]
    string? Url = null,
    [property: Option("--sha256", help: "Archive SHA-256 (64 hex) for a custom URL.")]
    string? Sha256 = null,
    [property: Option("--sha512", help: "Archive SHA-512 (128 hex) for a custom URL.")]
    string? Sha512 = null,
    [property: Option("--runner-version", help: "Version label; defaults to the archive root name.")]
    string? Version = null,
    [property: Flag("--replace", help: "Reinstall an existing managed id.")]
    bool Replace = false,
    [property: Flag("--yes", help: "Download and write the runner.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Removes one managed runner.</summary>
[Command("re.product/library.runner.remove", Summary = "Remove a managed runner",
    PayloadType = "ManagedRunnerActionResult", Execution = CommandExecution.Standard,
    Description =
        "Deletes the managed runner directory and record. Profiles that still reference it are "
        + "refused unless --force is passed. Discovery-only runners are never touched.",
    Examples = new[] { "rl library runner remove wine-ge-8-26 --yes" })]
public sealed class LibraryRunnerRemoveCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryRunnerRemoveInput>(
        service, "library.runner.remove");

/// <summary>Input for removing a managed runner.</summary>
public sealed record LibraryRunnerRemoveInput(
    [property: Argument("id", help: "Managed runner id.")] string Id,
    [property: Flag("--yes", help: "Confirm deleting the runner directory.",
        Effect = ParamEffect.Delete)]
    bool Yes = false,
    [property: Flag("--force", help: "Remove even when a profile references the runner.")]
    bool Force = false);

/// <summary>Initializes the Wine prefix of one profile.</summary>
[Command("re.product/library.prefix.init", Summary = "Initialize a Wine prefix",
    PayloadType = "LocalGameActionResult", Execution = CommandExecution.Standard,
    Description =
        "Runs wineboot -u for a wine profile and waits for it to finish. The prefix directory is "
        + "created when missing; other runner kinds own their own prefix lifecycle.",
    Examples = new[]
    {
        "rl library prefix init skyrim --profile default --yes",
    })]
public sealed class LibraryPrefixInitCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPrefixInitInput>(service, "library.prefix.init");

/// <summary>Input for initializing a Wine prefix.</summary>
public sealed record LibraryPrefixInitInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Actually run wineboot; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Runs winetricks against one game's Wine prefix.</summary>
[Command("re.product/library.prefix.winetricks", Summary = "Run winetricks in a prefix",
    PayloadType = "PrefixToolResult", Execution = CommandExecution.Standard,
    Description =
        "Runs the discovered winetricks (or RL_WINETRICKS) with the profile prefix and waits for "
        + "it to finish. Only wine profiles are supported; winetricks may download and install "
        + "components into the prefix, so --yes is required. Verbs are passed as arguments, not "
        + "through a shell.",
    Examples = new[]
    {
        "rl library prefix winetricks skyrim corefonts --yes",
        "rl library prefix winetricks skyrim 'dotnet48 vcrun2019' --yes",
    })]
public sealed class LibraryPrefixWinetricksCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPrefixWinetricksInput>(
        service, "library.prefix.winetricks");

/// <summary>Input for running winetricks.</summary>
public sealed record LibraryPrefixWinetricksInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Argument("verbs", help: "Winetricks verb(s), quoted when more than one.")]
    string Verbs,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Run winetricks; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Starts winecfg for one game's prefix.</summary>
[Command("re.product/library.prefix.winecfg", Summary = "Open winecfg for a prefix",
    PayloadType = "PrefixToolResult", Execution = CommandExecution.Standard,
    Description =
        "Starts winecfg with the profile prefix and returns its process id. The profile must "
        + "have an initialized prefix; --yes starts the GUI.",
    Examples = new[] { "rl library prefix winecfg skyrim --yes" })]
public sealed class LibraryPrefixWinecfgCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPrefixWinecfgInput>(
        service, "library.prefix.winecfg");

/// <summary>Input for starting winecfg.</summary>
public sealed record LibraryPrefixWinecfgInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Start winecfg; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Starts regedit for one game's prefix.</summary>
[Command("re.product/library.prefix.regedit", Summary = "Open regedit for a prefix",
    PayloadType = "PrefixToolResult", Execution = CommandExecution.Standard,
    Description =
        "Starts regedit with the profile prefix and returns its process id. --file imports one "
        + "registry file. The profile must have an initialized prefix; --yes starts the GUI.",
    Examples = new[]
    {
        "rl library prefix regedit skyrim --yes",
        "rl library prefix regedit skyrim --file ~/settings.reg --yes",
    })]
public sealed class LibraryPrefixRegeditCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryPrefixRegeditInput>(
        service, "library.prefix.regedit");

/// <summary>Input for starting regedit.</summary>
public sealed record LibraryPrefixRegeditInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Option("--file", help: "Optional .reg file to import.")]
    string? File = null,
    [property: Flag("--yes", help: "Start regedit; without it only preview.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Plans a local installer recipe without changing files.</summary>
[Command("re.product/library.install.plan", Summary = "Plan an installer recipe",
    PayloadType = "LibraryInstallPlan", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads a JSON or supported YAML recipe and reports stages, sources, bytes and irreversible "
        + "steps. Planning creates no directory, downloads nothing and writes no file.",
    Examples = new[]
    {
        "rl library install plan ~/Recipes/example.yaml",
        "rl library install plan recipe.json --install-dir ~/Games/Example",
    })]
public sealed class LibraryInstallPlanCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryInstallPlanInput>(
        service, "library.install.plan");

/// <summary>Input for planning an installer.</summary>
public sealed record LibraryInstallPlanInput(
    [property: Argument("recipe", help: "Path to a JSON, YAML or YML installer recipe.")]
    string Recipe,
    [property: Option("--install-dir", help: "Target directory; defaults under RL_LIBRARY_ROOT.")]
    string? InstallDir = null);

/// <summary>Runs a local installer recipe after explicit consent.</summary>
[Command("re.product/library.install.run", Summary = "Run an installer recipe",
    PayloadType = "LibraryInstallResult", Execution = CommandExecution.Standard,
    Description =
        "Validates every path, verifies every download, and executes stages in order. Without "
        + "--yes only previews. The install root must be empty or already carry this recipe's "
        + "journal. A successful recipe can create the game entry it describes.",
    Examples = new[]
    {
        "rl library install run ~/Recipes/example.yaml --yes",
        "rl library install run recipe.json --install-dir ~/Games/Example --yes",
    })]
public sealed class LibraryInstallRunCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryInstallRunInput>(
        service, "library.install.run");

/// <summary>Input for running an installer.</summary>
public sealed record LibraryInstallRunInput(
    [property: Argument("recipe", help: "Path to a JSON, YAML or YML installer recipe.")]
    string Recipe,
    [property: Option("--install-dir", help: "Target directory; defaults under RL_LIBRARY_ROOT.")]
    string? InstallDir = null,
    [property: Flag("--yes", help: "Execute the plan and write files.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Shows the durable state of one installer recipe.</summary>
[Command("re.product/library.install.status", Summary = "Show installer status",
    PayloadType = "LibraryInstallStatus", Execution = CommandExecution.ReadOnly,
    Description = "Reads the install record and journal progress without changing anything.",
    Examples = new[] { "rl library install status example" })]
public sealed class LibraryInstallStatusCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryInstallStatusInput>(
        service, "library.install.status");

/// <summary>Input for installer status.</summary>
public sealed record LibraryInstallStatusInput(
    [property: Argument("id", help: "Recipe id.")] string Id);

/// <summary>Resumes a failed installer at its recorded step.</summary>
[Command("re.product/library.install.repair", Summary = "Repair an installer",
    PayloadType = "LibraryInstallResult", Execution = CommandExecution.Standard,
    Description =
        "Resumes a failed or interrupted recipe at the recorded stage and step. The recipe must "
        + "still have the same content hash. Requires --yes and warns about irreversible stages.",
    Examples = new[] { "rl library install repair example --yes" })]
public sealed class LibraryInstallRepairCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryInstallRepairInput>(
        service, "library.install.repair");

/// <summary>Input for installer repair.</summary>
public sealed record LibraryInstallRepairInput(
    [property: Argument("id", help: "Recipe id.")] string Id,
    [property: Flag("--yes", help: "Resume the recorded plan and write files.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Lists pinned DXVK/VKD3D offers and managed component downloads.</summary>
[Command("re.product/library.component.list", Summary = "List DXVK/VKD3D components",
    PayloadType = "ComponentListResult", Execution = CommandExecution.ReadOnly,
    Description =
        "Shows the pinned DXVK and VKD3D-Proton catalog plus any component archives already "
        + "downloaded under the managed component root.",
    Examples = new[] { "rl library component list", "rl library component list --json" })]
public sealed class LibraryComponentListCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryComponentListInput>(
        service, "library.component.list");

/// <summary>Input for the component catalog and installed set.</summary>
public sealed record LibraryComponentListInput();

/// <summary>Downloads and verifies a pinned DXVK or VKD3D-Proton archive.</summary>
[Command("re.product/library.component.install", Summary = "Install a component archive",
    PayloadType = "ManagedComponentActionResult", Execution = CommandExecution.Standard,
    Description =
        "Resolves a catalog id or kind (dxvk, vkd3d), downloads and verifies the pinned archive, "
        + "and extracts its DLLs under the managed component root. Without --yes only previews.",
    Examples = new[]
    {
        "rl library component install dxvk --yes",
        "rl library component install vkd3d-proton-3.1 --yes",
    })]
public sealed class LibraryComponentInstallCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryComponentInstallInput>(
        service, "library.component.install");

/// <summary>Input for installing a managed component.</summary>
public sealed record LibraryComponentInstallInput(
    [property: Argument("id", help: "Catalog id or kind: dxvk, vkd3d.")]
    string Id,
    [property: Flag("--replace", help: "Reinstall an existing component id.")]
    bool Replace = false,
    [property: Flag("--yes", help: "Download and write the component.",
        Effect = ParamEffect.Process)]
    bool Yes = false);

/// <summary>Removes one downloaded managed component; prefix copies are independent.</summary>
[Command("re.product/library.component.remove", Summary = "Remove a managed component",
    PayloadType = "ManagedComponentActionResult", Execution = CommandExecution.Standard,
    Description =
        "Deletes the managed component archive and extracted files. Prefixes that already "
        + "received the DLLs keep their copies and backups until reverted separately.",
    Examples = new[] { "rl library component remove dxvk-3.2 --yes" })]
public sealed class LibraryComponentRemoveCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryComponentRemoveInput>(
        service, "library.component.remove");

/// <summary>Input for removing a managed component.</summary>
public sealed record LibraryComponentRemoveInput(
    [property: Argument("id", help: "Managed component id.")] string Id,
    [property: Flag("--yes", help: "Confirm deleting the component directory.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Copies a managed DXVK/VKD3D set into a profile prefix and sets DLL overrides.</summary>
[Command("re.product/library.component.apply", Summary = "Apply a component to a prefix",
    PayloadType = "ManagedComponentActionResult", Execution = CommandExecution.Standard,
    Description =
        "Copies the selected component into an initialized prefix, backing up existing DLLs, "
        + "and sets native DLL overrides on the profile. The change is reversible with "
        + "'library component revert'. Without --yes only previews.",
    Examples = new[]
    {
        "rl library component apply skyrim dxvk --yes",
        "rl library component apply skyrim vkd3d --component vkd3d-proton-3.1 --yes",
    })]
public sealed class LibraryComponentApplyCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryComponentApplyInput>(
        service, "library.component.apply");

/// <summary>Input for applying a component to a game prefix.</summary>
public sealed record LibraryComponentApplyInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Argument("kind", help: "Component kind: dxvk or vkd3d.")]
    string Kind,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Option("--component", help: "Exact managed component id; defaults to the newest.")]
    string? Component = null,
    [property: Flag("--yes", help: "Copy DLLs and update the profile.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Restores the DLL backups and profile overrides for one component.</summary>
[Command("re.product/library.component.revert", Summary = "Revert a prefix component",
    PayloadType = "ManagedComponentActionResult", Execution = CommandExecution.Standard,
    Description =
        "Restores the DLLs that were present before the component was applied, removes files "
        + "Rook created and restores the profile's DLL overrides. Requires --yes.",
    Examples = new[] { "rl library component revert skyrim dxvk --yes" })]
public sealed class LibraryComponentRevertCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryComponentRevertInput>(
        service, "library.component.revert");

/// <summary>Input for reverting a prefix component.</summary>
public sealed record LibraryComponentRevertInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Argument("kind", help: "Component kind: dxvk or vkd3d.")]
    string Kind,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null,
    [property: Flag("--yes", help: "Restore DLLs and profile overrides.",
        Effect = ParamEffect.Delete)]
    bool Yes = false);

/// <summary>Reports the components and DLL overrides recorded in a profile prefix.</summary>
[Command("re.product/library.component.status", Summary = "Show prefix components",
    PayloadType = "PrefixComponentStatus", Execution = CommandExecution.ReadOnly,
    Description =
        "Reads the prefix manifest and reports installed DXVK/VKD3D versions, their file counts "
        + "and the profile's DLL overrides. It never starts Wine or writes files.",
    Examples = new[] { "rl library component status skyrim" })]
public sealed class LibraryComponentStatusCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryComponentStatusInput>(
        service, "library.component.status");

/// <summary>Input for prefix component status.</summary>
public sealed record LibraryComponentStatusInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--profile", help: "Launch profile id; defaults to the default profile.")]
    string? Profile = null);

/// <summary>Exports the library as a portable JSON document.</summary>
[Command("re.product/library.export", Summary = "Export the local library",
    PayloadType = "LibraryExport", Execution = CommandExecution.Standard,
    Description =
        "Writes recipes, metadata, artwork paths and play stats to one JSON file. Game files and "
        + "prefixes are not included. An existing file needs --yes.",
    Examples = new[] { "rl library export --output ~/rook-library.json" })]
public sealed class LibraryExportCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryExportInput>(service, "library.export");

/// <summary>Input for exporting the library.</summary>
public sealed record LibraryExportInput(
    [property: Option("--output", required: true, help: "Destination JSON file.")]
    string Output,
    [property: Flag("--yes", help: "Overwrite an existing file.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Imports local recipes from another launcher or a Rook export.</summary>
[Command("re.product/library.import", Summary = "Import local games",
    PayloadType = "LibraryImportResult", Execution = CommandExecution.Standard,
    Description =
        "Finds local recipes without changing the source launcher. Sources are lutris, steam "
        + "(non-Steam shortcuts), steam-apps (installed Steam manifests), heroic, gog, bottles, "
        + "retroarch and rook (a file written by 'rl library export'). Import is additive: an "
        + "existing library id is skipped. Pass --yes to write; without it the command only previews.",
    Examples = new[]
    {
        "rl library import --from lutris",
        "rl library import --from steam --yes",
        "rl library import --from heroic --yes",
        "rl library import --from retroarch --yes",
        "rl library import --from rook --file ~/rook-library.json --yes",
    })]
public sealed class LibraryImportCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryImportInput>(service, "library.import");

/// <summary>Input for importing local recipes.</summary>
public sealed record LibraryImportInput(
    [property: Option("--from", required: true, help:
        "Source: lutris, steam, steam-apps, heroic, gog, bottles, retroarch or rook.")]
    string From,
    [property: Option("--file", help: "Source JSON file; required for --from rook.")]
    string? File = null,
    [property: Flag("--yes", help: "Write the imported recipes; without it only preview.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Copies current local artwork into Rook's managed cache.</summary>
[Command("re.product/library.artwork.cache", Summary = "Cache local artwork",
    PayloadType = "LibraryArtworkResult", Execution = CommandExecution.Standard,
    Description =
        "Copies logo, cover, banner, hero and icon paths into RL_LIBRARY_ARTWORK so the library "
        + "does not depend on another launcher's image files. Without --id every game is considered. "
        + "Without --yes only previews the source and destination paths.",
    Examples = new[]
    {
        "rl library artwork cache --id factorio",
        "rl library artwork cache --yes",
    })]
public sealed class LibraryArtworkCacheCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryArtworkCacheInput>(
        service, "library.artwork.cache");

/// <summary>Input for caching local artwork.</summary>
public sealed record LibraryArtworkCacheInput(
    [property: Option("--id", help: "Cache one game; omit to consider the whole library.")]
    string? Id = null,
    [property: Flag("--yes", help: "Copy the images into the managed cache.",
        Effect = ParamEffect.Write)]
    bool Yes = false);

/// <summary>Refreshes optional online metadata and artwork for one game.</summary>
[Command("re.product/library.metadata.fetch", Summary = "Fetch online metadata",
    PayloadType = "LibraryMetadataResult", Execution = CommandExecution.Standard,
    Description =
        "Fetches metadata and artwork through an ordered provider chain and fills only fields the "
        + "local record does not already declare, so manual values from 'rl library set' always win. "
        + "Providers are steam, igdb and steamgriddb; auto selects the configured ones. Without --yes "
        + "the command only lists the chain; artwork is stored in the managed artwork cache.",
    Examples = new[]
    {
        "rl library metadata fetch steam-app --provider auto --yes",
        "rl library metadata fetch demo --provider igdb,steam --yes",
        "rl library metadata fetch demo --provider steamgriddb --yes",
    })]
public sealed class LibraryMetadataFetchCommand(ILibraryOperations service)
    : ProductCommand<ILibraryOperations, LibraryMetadataFetchInput>(
        service, "library.metadata.fetch");

/// <summary>Input for an online metadata refresh.</summary>
public sealed record LibraryMetadataFetchInput(
    [property: Argument("id", help: "Local game id.")] string Id,
    [property: Option("--provider", help:
        "auto, or a comma-separated order of steam, igdb and steamgriddb.")]
    string Provider = "auto",
    [property: Flag("--yes", help: "Fetch and write metadata and artwork.",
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
    /// <summary>Registers the game, profile, import/export and launch surface.</summary>
    public static void AddLibraryCommands(this IPluginBuilder builder)
    {
        builder.AddCommand<LibraryAddCommand, LibraryAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryListCommand, LibraryListInput, ProductCommandResult>();
        builder.AddCommand<LibraryStatusCommand, LibraryStatusInput, ProductCommandResult>();
        builder.AddCommand<LibrarySetCommand, LibrarySetInput, ProductCommandResult>();
        builder.AddCommand<LibraryProfileAddCommand, LibraryProfileAddInput, ProductCommandResult>();
        builder.AddCommand<LibraryProfileSetCommand, LibraryProfileSetInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryProfileRemoveCommand, LibraryProfileRemoveInput, ProductCommandResult>();
        builder.AddCommand<LibraryProfileUseCommand, LibraryProfileUseInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerListCommand, LibraryRunnerListInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerCatalogCommand, LibraryRunnerCatalogInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerUpdateCommand, LibraryRunnerUpdateInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerInstallCommand, LibraryRunnerInstallInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryRunnerRemoveCommand, LibraryRunnerRemoveInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixInitCommand, LibraryPrefixInitInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixWinetricksCommand, LibraryPrefixWinetricksInput,
            ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixWinecfgCommand, LibraryPrefixWinecfgInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryPrefixRegeditCommand, LibraryPrefixRegeditInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallPlanCommand, LibraryInstallPlanInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallRunCommand, LibraryInstallRunInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallStatusCommand, LibraryInstallStatusInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryInstallRepairCommand, LibraryInstallRepairInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentListCommand, LibraryComponentListInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentInstallCommand, LibraryComponentInstallInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentRemoveCommand, LibraryComponentRemoveInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentApplyCommand, LibraryComponentApplyInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentRevertCommand, LibraryComponentRevertInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryComponentStatusCommand, LibraryComponentStatusInput, ProductCommandResult>();
        builder.AddCommand<LibraryExportCommand, LibraryExportInput, ProductCommandResult>();
        builder.AddCommand<LibraryImportCommand, LibraryImportInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryArtworkCacheCommand, LibraryArtworkCacheInput, ProductCommandResult>();
        builder.AddCommand<
            LibraryMetadataFetchCommand, LibraryMetadataFetchInput, ProductCommandResult>();
        builder.AddCommand<LibraryPlayCommand, LibraryPlayInput, ProductCommandResult>();
        builder.AddCommand<LibraryRunningCommand, LibraryRunningInput, ProductCommandResult>();
        builder.AddCommand<LibrarySessionsCommand, LibrarySessionsInput, ProductCommandResult>();
        builder.AddCommand<LibraryStopCommand, LibraryStopInput, ProductCommandResult>();
        builder.AddCommand<LibraryRemoveCommand, LibraryRemoveInput, ProductCommandResult>();
    }
}
