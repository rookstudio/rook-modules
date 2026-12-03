using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Module.Sdk;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>Executes the local library use cases. Every write is explicit; the module stores
/// recipes and presentation metadata, plus separately managed runtime and prefix components.
/// Game files are never owned or modified except for the reversible prefix DLL copy.</summary>
internal sealed class LibraryOperations(
    LibraryRepository repository,
    ManagedRunnerRepository managedRunners,
    ManagedComponentRepository managedComponents,
    LibraryInstaller installer,
    LibrarySessionRepository sessions,
    DaemonGateway? daemon,
    ModuleOptions options,
    LibraryArtworkCache artworkCache)
    : ILibraryOperations
{
    private const string RookSource = "rook";
    private const int ExportSchemaVersion = 2;

    private static readonly JsonSerializerOptions ExportJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<ProductCommandResult> ExecuteAsync(
        string operation,
        object input,
        IExecutionContext context,
        CancellationToken ct)
    {
        try
        {
            return (operation, input) switch
            {
                ("library.add", LibraryAddInput value) => await AddAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.list", LibraryListInput value) => await ListAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.status", LibraryStatusInput value) => await StatusAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.set", LibrarySetInput value) => await SetAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.profile.add", LibraryProfileAddInput value) =>
                    await ProfileAddAsync(value, ct).ConfigureAwait(false),
                ("library.profile.set", LibraryProfileSetInput value) =>
                    await ProfileSetAsync(value, ct).ConfigureAwait(false),
                ("library.profile.remove", LibraryProfileRemoveInput value) =>
                    await ProfileRemoveAsync(value, ct).ConfigureAwait(false),
                ("library.profile.use", LibraryProfileUseInput value) =>
                    await ProfileUseAsync(value, ct).ConfigureAwait(false),
                ("library.runner.list", LibraryRunnerListInput) =>
                    await RunnerListAsync(ct).ConfigureAwait(false),
                ("library.runner.catalog", LibraryRunnerCatalogInput) =>
                    await RunnerCatalogAsync(ct).ConfigureAwait(false),
                ("library.runner.update", LibraryRunnerUpdateInput value) =>
                    await RunnerUpdateAsync(value, ct).ConfigureAwait(false),
                ("library.runner.install", LibraryRunnerInstallInput value) =>
                    await RunnerInstallAsync(value, ct).ConfigureAwait(false),
                ("library.runner.remove", LibraryRunnerRemoveInput value) =>
                    await RunnerRemoveAsync(value, ct).ConfigureAwait(false),
                ("library.prefix.init", LibraryPrefixInitInput value) =>
                    await PrefixInitAsync(value, ct).ConfigureAwait(false),
                ("library.prefix.winetricks", LibraryPrefixWinetricksInput value) =>
                    await PrefixWinetricksAsync(value, ct).ConfigureAwait(false),
                ("library.prefix.winecfg", LibraryPrefixWinecfgInput value) =>
                    await PrefixGuiToolAsync(
                        value.Id, value.Profile, "winecfg", null, value.Yes, ct)
                        .ConfigureAwait(false),
                ("library.prefix.regedit", LibraryPrefixRegeditInput value) =>
                    await PrefixGuiToolAsync(
                        value.Id, value.Profile, "regedit", value.File, value.Yes, ct)
                        .ConfigureAwait(false),
                ("library.install.plan", LibraryInstallPlanInput value) =>
                    await InstallPlanAsync(value, ct).ConfigureAwait(false),
                ("library.install.run", LibraryInstallRunInput value) =>
                    await InstallRunAsync(value, ct).ConfigureAwait(false),
                ("library.install.status", LibraryInstallStatusInput value) =>
                    await InstallStatusAsync(value, ct).ConfigureAwait(false),
                ("library.install.repair", LibraryInstallRepairInput value) =>
                    await InstallRepairAsync(value, ct).ConfigureAwait(false),
                ("library.component.list", LibraryComponentListInput) =>
                    await ComponentListAsync(ct).ConfigureAwait(false),
                ("library.component.install", LibraryComponentInstallInput value) =>
                    await ComponentInstallAsync(value, ct).ConfigureAwait(false),
                ("library.component.remove", LibraryComponentRemoveInput value) =>
                    await ComponentRemoveAsync(value, ct).ConfigureAwait(false),
                ("library.component.apply", LibraryComponentApplyInput value) =>
                    await ComponentApplyAsync(value, ct).ConfigureAwait(false),
                ("library.component.revert", LibraryComponentRevertInput value) =>
                    await ComponentRevertAsync(value, ct).ConfigureAwait(false),
                ("library.component.status", LibraryComponentStatusInput value) =>
                    await ComponentStatusAsync(value, ct).ConfigureAwait(false),
                ("library.export", LibraryExportInput value) => await ExportAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.import", LibraryImportInput value) => await ImportAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.artwork.cache", LibraryArtworkCacheInput value) =>
                    await ArtworkCacheAsync(value, ct).ConfigureAwait(false),
                ("library.metadata.fetch", LibraryMetadataFetchInput value) =>
                    await MetadataFetchAsync(value, ct).ConfigureAwait(false),
                ("library.play", LibraryPlayInput value) => await PlayAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.running", LibraryRunningInput) => await RunningAsync(ct)
                    .ConfigureAwait(false),
                ("library.sessions", LibrarySessionsInput value) => await SessionsAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.stop", LibraryStopInput value) => await StopAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.remove", LibraryRemoveInput value) => await RemoveAsync(value, ct)
                    .ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Local library operation '{operation}' is not available in this build."),
            };
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (InstallerException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (LibraryArtworkException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }
    }

    private async Task<ProductCommandResult> AddAsync(
        LibraryAddInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        if (!IsValidId(id))
            return InvalidId();

        var name = input.Name.Trim();
        if (name.Length == 0)
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, "A display name is required.");

        if (!TryYear(input.Year, out var yearError))
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, yearError);

        var (managedRunner, runnerError) = await ResolveManagedRunnerAsync(
            input.RunnerId, ct).ConfigureAwait(false);
        if (runnerError is not null)
            return runnerError;
        if (!TryProfile(
                "default",
                "Default",
                input.Executable,
                managedRunner?.Executable ?? input.Runner,
                input.RunnerArguments,
                input.WorkingDirectory,
                input.Prefix,
                input.Arguments,
                input.Environment,
                managedRunner?.Kind ?? input.RunnerKind,
                input.WineArch,
                input.DllOverrides,
                input.Wrappers,
                managedRunner?.Id,
                isDefault: true,
                out var profile,
                out var profileError))
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, profileError);
        }

        var metadata = new LocalGameMetadata(
            input.Year,
            Optional(input.Developer),
            Optional(input.Publisher),
            Optional(input.Platform),
            Optional(input.Description),
            ListOrNull(input.Genres),
            RookSource,
            null);
        var artwork = new LocalGameArtwork(
            PathOrNull(input.Logo),
            PathOrNull(input.Cover),
            PathOrNull(input.Banner),
            PathOrNull(input.Hero),
            PathOrNull(input.Icon));
        var game = new LocalGame(
            id,
            name,
            Optional(input.SortName),
            metadata,
            artwork,
            [profile],
            ListOrNull(input.Categories),
            ListOrNull(input.Tags),
            input.Favorite,
            input.Hidden,
            Optional(input.Notes),
            DateTimeOffset.UtcNow);
        if (!await repository.TryAddAsync(game, ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Duplicate,
                $"A local game with id '{id}' already exists. Remove it before adding another.");
        }

        return StatusResult(game, profile);
    }

    private async Task<ProductCommandResult> SetAsync(
        LibrarySetInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);

        HashSet<string> clear;
        try
        {
            clear = ParseClear(input.Clear);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        if (Conflicts(input, clear))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "A field cannot be set and cleared in the same command.");
        }

        if (input.Favorite && input.NoFavorite || input.Hidden && input.NoHidden)
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "A flag and its negative cannot be passed together.");

        if (!TryYear(input.Year, out var yearError))
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, yearError);

        if (input.Executable is not null
            && string.IsNullOrWhiteSpace(input.Executable))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "An executable cannot be blank.");
        }

        if (input.Environment is not null)
        {
            try
            {
                LibraryText.EnvironmentAssignments(input.Environment);
            }
            catch (ArgumentException exception)
            {
                return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
            }
        }

        if (input.RunnerKind is { Length: > 0 } kind
            && !LibraryRunnerKinds.IsKnown(LibraryRunnerKinds.Normalize(kind)))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid,
                "Runner kind must be native, wine, proton, emulator or custom.");
        }

        if (input.WineArch is { Length: > 0 } arch && !IsWineArch(arch))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "Wine architecture must be win64 or win32.");
        }

        if (input.DllOverrides is not null)
        {
            try
            {
                LibraryText.EnvironmentAssignments(input.DllOverrides);
            }
            catch (ArgumentException exception)
            {
                return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
            }
        }

        if (input.Wrappers is not null
            && LibraryText.List(input.Wrappers).Any(string.IsNullOrWhiteSpace))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "Wrapper commands cannot be blank.");
        }

        var name = input.Name is null ? game.Name : input.Name.Trim();
        if (name.Length == 0)
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, "A display name is required.");

        if (game.DefaultProfile is null)
            return ProductCommandResult.Refusal(
                LocalGameErrors.ProfileInvalid, "This entry has no launch profile; add one first.");

        var (managedRunner, runnerError) = await ResolveManagedRunnerAsync(
            input.RunnerId, ct).ConfigureAwait(false);
        if (runnerError is not null)
            return runnerError;

        LocalGame? updated = null;
        var result = await repository.UpdateAsync(
            id,
            current =>
            {
                updated = ApplySet(current, input, clear, name, managedRunner);
                return updated;
            },
            ct).ConfigureAwait(false);
        if (result is null || updated is null)
            return NotFound(id);
        return StatusResult(updated, updated.DefaultProfile);
    }

    private static LocalGame ApplySet(
        LocalGame game,
        LibrarySetInput input,
        HashSet<string> clear,
        string name,
        ManagedRunner? managedRunner)
    {
        var profile = game.DefaultProfile!;
        var metadata = game.MetadataOrEmpty;
        var artwork = game.ArtworkOrEmpty;
        var nextMetadata = new LocalGameMetadata(
            clear.Contains("year") ? null : input.Year ?? metadata.Year,
            clear.Contains("developer") ? null : Text(input.Developer, metadata.Developer),
            clear.Contains("publisher") ? null : Text(input.Publisher, metadata.Publisher),
            clear.Contains("platform") ? null : Text(input.Platform, metadata.Platform),
            clear.Contains("description") ? null : Text(input.Description, metadata.Description),
            clear.Contains("genre")
                ? null
                : input.Genres is null
                    ? metadata.Genres
                    : ListOrNull(input.Genres),
            metadata.Source,
            metadata.SourceId);
        var nextArtwork = new LocalGameArtwork(
            clear.Contains("logo") ? null : PathText(input.Logo, artwork.Logo),
            clear.Contains("cover") ? null : PathText(input.Cover, artwork.Cover),
            clear.Contains("banner") ? null : PathText(input.Banner, artwork.Banner),
            clear.Contains("hero") ? null : PathText(input.Hero, artwork.Hero),
            clear.Contains("icon") ? null : PathText(input.Icon, artwork.Icon));
        var nextKind = managedRunner?.Kind
            ?? (input.RunnerKind is null
                ? input.Runner is null
                    ? profile.RunnerKind
                    : LibraryRunnerKinds.Infer(input.Runner, null)
                : LibraryRunnerKinds.Normalize(input.RunnerKind));
        var nextRunner = managedRunner?.Executable
            ?? (input.Runner is null ? profile.Runner : NormalizeRunner(input.Runner));
        if (input.Runner is null
            && input.RunnerKind is not null
            && nextKind is LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton
            && (string.IsNullOrWhiteSpace(nextRunner)
                || nextRunner.Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)))
        {
            nextRunner = nextKind == LibraryRunnerKinds.Wine ? "wine" : "proton";
        }

        var nextArch = clear.Contains("wine-arch")
            ? null
            : input.WineArch is null
                ? profile.WineArch
                : Optional(input.WineArch);
        if (nextKind != LibraryRunnerKinds.Wine)
            nextArch = null;
        else if (string.IsNullOrWhiteSpace(nextArch))
            nextArch = "win64";
        var nextRunnerArguments = clear.Contains("runner-args")
            ? null
            : input.RunnerArguments is null
                ? profile.RunnerArguments
                : Optional(input.RunnerArguments);
        if (nextKind == LibraryRunnerKinds.Proton
            && string.IsNullOrWhiteSpace(nextRunnerArguments))
        {
            nextRunnerArguments = "run";
        }

        var nextRunnerId = clear.Contains("runner-id")
            ? null
            : managedRunner?.Id
                ?? (input.RunnerId is null
                    ? (input.Runner is null ? profile.RunnerId : null)
                    : input.RunnerId);
        var nextProfile = profile with
        {
            Executable = input.Executable is null
                ? profile.Executable
                : LibraryText.NormalizeProgram(input.Executable),
            Runner = nextRunner,
            RunnerKind = nextKind,
            RunnerId = nextRunnerId,
            WineArch = nextArch,
            DllOverrides = clear.Contains("dll-override")
                ? null
                : input.DllOverrides is null
                    ? profile.DllOverrides
                    : OverridesOrNull(input.DllOverrides),
            Wrappers = clear.Contains("wrapper")
                ? null
                : input.Wrappers is null
                    ? profile.Wrappers
                    : ListOrNull(input.Wrappers),
            RunnerArguments = nextRunnerArguments,
            WorkingDirectory = clear.Contains("workdir")
                ? null
                : input.WorkingDirectory is null
                    ? profile.WorkingDirectory
                    : DirectoryPath(input.WorkingDirectory),
            Prefix = clear.Contains("prefix")
                ? null
                : input.Prefix is null
                    ? profile.Prefix
                    : DirectoryPath(input.Prefix),
            Arguments = clear.Contains("args")
                ? null
                : input.Arguments is null
                    ? profile.Arguments
                    : Optional(input.Arguments),
            Environment = clear.Contains("env")
                ? null
                : input.Environment is null
                    ? profile.Environment
                    : LibraryText.EnvironmentAssignments(input.Environment),
        };
        var profiles = game.ProfileList
            .Select(item => item.Id.Equals(profile.Id, StringComparison.Ordinal)
                ? nextProfile
                : item)
            .ToArray();
        return game with
        {
            Name = name,
            SortName = clear.Contains("sort-name")
                ? null
                : input.SortName is null
                    ? game.SortName
                    : Optional(input.SortName),
            Metadata = nextMetadata,
            Artwork = nextArtwork,
            Profiles = profiles,
            Categories = clear.Contains("categories")
                ? null
                : input.Categories is null
                    ? game.Categories
                    : ListOrNull(input.Categories),
            Tags = clear.Contains("tags")
                ? null
                : input.Tags is null
                    ? game.Tags
                    : ListOrNull(input.Tags),
            Favorite = input.Favorite || (!input.NoFavorite && game.Favorite),
            Hidden = input.Hidden || (!input.NoHidden && game.Hidden),
            Notes = clear.Contains("notes")
                ? null
                : input.Notes is null
                    ? game.Notes
                    : Optional(input.Notes),
        };
    }

    private async Task<ProductCommandResult> ListAsync(
        LibraryListInput input,
        CancellationToken ct)
    {
        if (input.Limit is <= 0)
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "--limit must be greater than zero.");
        if (input.Sort is { Length: > 0 } sort
            && sort.Trim().ToLowerInvariant() is not ("name" or "added" or "last-played"
                or "playtime" or "year"))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid,
                "Unknown --sort. Use name, added, last-played, playtime or year.");
        }

        var all = await repository.ListAsync(ct).ConfigureAwait(false);
        var filtered = all
            .Where(game => Matches(game, input))
            .ToArray();
        var sorted = Sort(filtered, input.Sort, input.Descending).ToArray();
        var limited = input.Limit is { } limit ? sorted.Take(limit).ToArray() : sorted;
        var views = limited.Select(LibraryPresentation.ViewOf).ToArray();
        var fields = LibraryPresentation.ListFields(views, filtered.Length);
        return new RichProductResult(
            true,
            fields,
            LibraryPresentation.ListView(views),
            new LocalGameList(views, filtered.Length));
    }

    private async Task<ProductCommandResult> StatusAsync(
        LibraryStatusInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var selected = game.FindProfile(input.Profile);
        if (selected is null)
            return ProfileNotFound(input.Profile ?? "");
        return StatusResult(game, selected);
    }

    private async Task<ProductCommandResult> ProfileAddAsync(
        LibraryProfileAddInput input,
        CancellationToken ct)
    {
        var gameId = input.GameId.Trim();
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(gameId);

        var profileId = input.ProfileId.Trim();
        if (!IsValidId(profileId))
            return InvalidProfileId();
        if (game.ProfileList.Any(profile =>
                profile.Id.Equals(profileId, StringComparison.Ordinal)))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ProfileDuplicate,
                $"Profile '{profileId}' already exists on '{gameId}'.");
        }

        var (managedRunner, runnerError) = await ResolveManagedRunnerAsync(
            input.RunnerId, ct).ConfigureAwait(false);
        if (runnerError is not null)
            return runnerError;
        if (!TryProfile(
                profileId,
                input.Name,
                input.Executable,
                managedRunner?.Executable ?? input.Runner,
                input.RunnerArguments,
                input.WorkingDirectory,
                input.Prefix,
                input.Arguments,
                input.Environment,
                managedRunner?.Kind ?? input.RunnerKind,
                input.WineArch,
                input.DllOverrides,
                input.Wrappers,
                managedRunner?.Id,
                input.Default || game.ProfileList.Count == 0,
                out var profile,
                out var profileError))
        {
            return ProductCommandResult.Refusal(LocalGameErrors.ProfileInvalid, profileError);
        }

        LocalGame? updated = null;
        var result = await repository.UpdateAsync(
            gameId,
            current =>
            {
                var profiles = current.ProfileList
                    .Select(item => input.Default ? item with { IsDefault = false } : item)
                    .Append(profile)
                    .ToArray();
                updated = current with { Profiles = profiles };
                return updated;
            },
            ct).ConfigureAwait(false);
        if (result is null || updated is null)
            return NotFound(gameId);
        return StatusResult(updated, profile);
    }

    private async Task<ProductCommandResult> ProfileSetAsync(
        LibraryProfileSetInput input,
        CancellationToken ct)
    {
        var gameId = input.GameId.Trim();
        var profileId = input.ProfileId.Trim();
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(gameId);
        if (game.FindProfile(profileId) is null)
            return ProfileNotFound(profileId);

        HashSet<string> clear;
        try
        {
            clear = ParseProfileClear(input.Clear);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        if (ProfileConflicts(input, clear))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "A field cannot be set and cleared in the same command.");
        }

        if (input.Name is not null && input.Name.Trim().Length == 0)
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, "A profile name is required.");
        if (input.Executable is not null && string.IsNullOrWhiteSpace(input.Executable))
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "An executable cannot be blank.");
        if (input.Environment is not null)
        {
            try
            {
                LibraryText.EnvironmentAssignments(input.Environment);
            }
            catch (ArgumentException exception)
            {
                return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
            }
        }

        if (input.RunnerKind is { Length: > 0 } kind
            && !LibraryRunnerKinds.IsKnown(LibraryRunnerKinds.Normalize(kind)))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid,
                "Runner kind must be native, wine, proton, emulator or custom.");
        }

        if (input.WineArch is { Length: > 0 } arch && !IsWineArch(arch))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "Wine architecture must be win64 or win32.");
        }

        if (input.DllOverrides is not null)
        {
            try
            {
                LibraryText.EnvironmentAssignments(input.DllOverrides);
            }
            catch (ArgumentException exception)
            {
                return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
            }
        }

        if (input.Wrappers is not null
            && LibraryText.List(input.Wrappers).Any(string.IsNullOrWhiteSpace))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "Wrapper commands cannot be blank.");
        }

        var (managedRunner, runnerError) = await ResolveManagedRunnerAsync(
            input.RunnerId, ct).ConfigureAwait(false);
        if (runnerError is not null)
            return runnerError;

        LocalGame? updated = null;
        var result = await repository.UpdateAsync(
            gameId,
            current =>
            {
                var profiles = current.ProfileList.Select(profile =>
                {
                    if (!profile.Id.Equals(profileId, StringComparison.Ordinal))
                        return profile;
                    var nextKind = managedRunner?.Kind
                        ?? (input.RunnerKind is null
                            ? input.Runner is null
                                ? profile.RunnerKind
                                : LibraryRunnerKinds.Infer(input.Runner, null)
                            : LibraryRunnerKinds.Normalize(input.RunnerKind));
                    var nextRunner = managedRunner?.Executable
                        ?? (input.Runner is null
                            ? profile.Runner
                            : NormalizeRunner(input.Runner));
                    if (input.Runner is null
                        && input.RunnerKind is not null
                        && nextKind is LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton
                        && (string.IsNullOrWhiteSpace(nextRunner)
                            || nextRunner.Equals(
                                LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)))
                    {
                        nextRunner = nextKind == LibraryRunnerKinds.Wine ? "wine" : "proton";
                    }

                    var nextArch = clear.Contains("wine-arch")
                        ? null
                        : input.WineArch is null
                            ? profile.WineArch
                            : Optional(input.WineArch);
                    if (nextKind != LibraryRunnerKinds.Wine)
                        nextArch = null;
                    else if (string.IsNullOrWhiteSpace(nextArch))
                        nextArch = "win64";
                    var nextRunnerArguments = clear.Contains("runner-args")
                        ? null
                        : Text(input.RunnerArguments, profile.RunnerArguments);
                    if (nextKind == LibraryRunnerKinds.Proton
                        && string.IsNullOrWhiteSpace(nextRunnerArguments))
                    {
                        nextRunnerArguments = "run";
                    }

                    var nextRunnerId = clear.Contains("runner-id")
                        ? null
                        : managedRunner?.Id
                            ?? (input.RunnerId is null
                                ? (input.Runner is null ? profile.RunnerId : null)
                                : input.RunnerId);
                    return profile with
                    {
                        Name = input.Name is null ? profile.Name : input.Name.Trim(),
                        Executable = input.Executable is null
                            ? profile.Executable
                            : LibraryText.NormalizeProgram(input.Executable),
                        Runner = nextRunner,
                        RunnerKind = nextKind,
                        RunnerId = nextRunnerId,
                        WineArch = nextArch,
                        DllOverrides = clear.Contains("dll-override")
                            ? null
                            : input.DllOverrides is null
                                ? profile.DllOverrides
                                : OverridesOrNull(input.DllOverrides),
                        Wrappers = clear.Contains("wrapper")
                            ? null
                            : input.Wrappers is null
                                ? profile.Wrappers
                                : ListOrNull(input.Wrappers),
                        RunnerArguments = nextRunnerArguments,
                        WorkingDirectory = clear.Contains("workdir")
                            ? null
                            : input.WorkingDirectory is null
                                ? profile.WorkingDirectory
                                : DirectoryPath(input.WorkingDirectory),
                        Prefix = clear.Contains("prefix")
                            ? null
                            : input.Prefix is null
                                ? profile.Prefix
                                : DirectoryPath(input.Prefix),
                        Arguments = clear.Contains("args")
                            ? null
                            : Text(input.Arguments, profile.Arguments),
                        Environment = clear.Contains("env")
                            ? null
                            : input.Environment is null
                                ? profile.Environment
                                : LibraryText.EnvironmentAssignments(input.Environment),
                    };
                }).ToArray();
                updated = current with { Profiles = profiles };
                return updated;
            },
            ct).ConfigureAwait(false);
        if (result is null || updated is null)
            return NotFound(gameId);
        return StatusResult(updated, updated.FindProfile(profileId));
    }

    private async Task<ProductCommandResult> ProfileRemoveAsync(
        LibraryProfileRemoveInput input,
        CancellationToken ct)
    {
        var gameId = input.GameId.Trim();
        var profileId = input.ProfileId.Trim();
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(gameId);
        var profile = game.FindProfile(profileId);
        if (profile is null)
            return ProfileNotFound(profileId);
        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.RemoveConfirmation,
                $"Re-run with --yes to remove profile '{profileId}' from '{gameId}'.");
        }

        if (game.ProfileList.Count <= 1)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ProfileLast,
                "A game must keep at least one launch profile. Remove the game instead.");
        }

        LocalGame? updated = null;
        var result = await repository.UpdateAsync(
            gameId,
            current =>
            {
                var remaining = current.ProfileList
                    .Where(item => !item.Id.Equals(profileId, StringComparison.Ordinal))
                    .ToArray();
                if (profile.IsDefault && remaining.Length > 0
                    && remaining.All(item => !item.IsDefault))
                {
                    remaining[0] = remaining[0] with { IsDefault = true };
                }

                updated = current with { Profiles = remaining };
                return updated;
            },
            ct).ConfigureAwait(false);
        if (result is null || updated is null)
            return NotFound(gameId);
        return StatusResult(updated, updated.DefaultProfile);
    }

    private async Task<ProductCommandResult> ProfileUseAsync(
        LibraryProfileUseInput input,
        CancellationToken ct)
    {
        var gameId = input.GameId.Trim();
        var profileId = input.ProfileId.Trim();
        var game = await repository.GetAsync(gameId, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(gameId);
        if (game.FindProfile(profileId) is null)
            return ProfileNotFound(profileId);
        LocalGame? updated = null;
        var result = await repository.UpdateAsync(
            gameId,
            current =>
            {
                updated = current with
                {
                    Profiles = current.ProfileList
                        .Select(profile => profile with
                        {
                            IsDefault = profile.Id.Equals(profileId, StringComparison.Ordinal),
                        })
                        .ToArray(),
                };
                return updated;
            },
            ct).ConfigureAwait(false);
        if (result is null || updated is null)
            return NotFound(gameId);
        return StatusResult(updated, updated.FindProfile(profileId));
    }

    private Task<ProductCommandResult> RunnerCatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RunnerCatalog catalog;
        try
        {
            catalog = RunnerCatalogLoader.Load(options);
        }
        catch (ManagedRunnerException exception)
        {
            return Task.FromResult(ProductCommandResult.Refusal(
                exception.Code, exception.Message));
        }

        var rows = catalog.Entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id, Emphasis.Muted),
            ProductPresentation.Cell(entry.Kind, Emphasis.Info),
            ProductPresentation.Cell(entry.Version),
            ProductPresentation.Cell($"{entry.HashAlgorithm} {entry.Hash[..12]}…", Emphasis.Muted),
            ProductPresentation.Cell(entry.Bytes.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Offers", catalog.Entries.Count.ToString(CultureInfo.InvariantCulture)),
            new("Wine", catalog.Entries.Count(entry => entry.Kind == LibraryRunnerKinds.Wine)
                .ToString(CultureInfo.InvariantCulture)),
            new("Proton", catalog.Entries.Count(entry => entry.Kind == LibraryRunnerKinds.Proton)
                .ToString(CultureInfo.InvariantCulture)),
        };
        return Task.FromResult<ProductCommandResult>(new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Runner catalog",
                },
                new TableSection(
                    ["Id", "Kind", "Version", "Checksum", "Bytes"], rows)
                {
                    Title = "Pinned offers",
                },
            ]),
            catalog));
    }

    private async Task<ProductCommandResult> RunnerUpdateAsync(
        LibraryRunnerUpdateInput input,
        CancellationToken ct)
    {
        if (input.All == (input.Id is not null))
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.Invalid, "Pass exactly one of --all or --id.");
        }

        RunnerCatalog catalog;
        try
        {
            catalog = RunnerCatalogLoader.Load(options);
        }
        catch (ManagedRunnerException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var installed = await managedRunners.ListAsync(ct).ConfigureAwait(false);
        var selected = input.All
            ? installed
            : installed.Where(runner =>
                runner.Id.Equals(input.Id!.Trim(), StringComparison.Ordinal)).ToArray();
        if (!input.All && selected.Count == 0)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound, $"No managed runner has id '{input.Id}'.");
        }

        var entries = new List<RunnerUpdateEntry>();
        foreach (var runner in selected)
        {
            var offer = catalog.Entries.FirstOrDefault(entry =>
                entry.Id.Equals(runner.Id, StringComparison.Ordinal));
            if (offer is null)
            {
                entries.Add(new RunnerUpdateEntry(
                    runner.Id, runner.Version, null, "no-offer",
                    "The pinned catalog has no entry with this id."));
                continue;
            }

            if (offer.Version.Equals(runner.Version, StringComparison.Ordinal)
                && offer.HashAlgorithm.Equals(runner.HashAlgorithm, StringComparison.Ordinal)
                && offer.Hash.Equals(runner.Hash, StringComparison.Ordinal))
            {
                entries.Add(new RunnerUpdateEntry(
                    runner.Id, runner.Version, offer.Version, "up-to-date", null));
                continue;
            }

            if (input.Check || !input.Yes)
            {
                entries.Add(new RunnerUpdateEntry(
                    runner.Id, runner.Version, offer.Version, "available",
                    "Re-run with --yes to apply this update."));
                continue;
            }

            var (updated, error) = await InstallManagedAsync(
                offer.Id,
                offer.Kind,
                offer.Version,
                offer.Url,
                offer.Hash,
                offer.HashAlgorithm,
                replace: true,
                ct).ConfigureAwait(false);
            entries.Add(error is null && updated is not null
                ? new RunnerUpdateEntry(runner.Id, runner.Version, offer.Version, "updated", null)
                : new RunnerUpdateEntry(
                    runner.Id, runner.Version, offer.Version, "failed",
                    error is null
                        ? null
                        : error.Fields
                            .Where(field => field.Label == "Error")
                            .Select(field => field.Value)
                            .FirstOrDefault()));
        }

        var rows = entries.Select(entry => new[]
        {
            ProductPresentation.Cell(entry.Id, Emphasis.Muted),
            ProductPresentation.Cell(entry.InstalledVersion ?? "—", Emphasis.Muted),
            ProductPresentation.Cell(entry.AvailableVersion ?? "—"),
            ProductPresentation.Cell(
                entry.Status,
                entry.Status is "failed" or "no-offer"
                    ? Emphasis.Warning
                    : entry.Status == "updated"
                        ? Emphasis.Positive
                        : Emphasis.Muted),
            ProductPresentation.Cell(entry.Detail ?? "—", Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Mode", input.Check ? "check" : input.Yes ? "apply" : "preview"),
            new("Runners", entries.Count.ToString(CultureInfo.InvariantCulture)),
            new("Updates", entries.Count(entry => entry.Status == "available")
                .ToString(CultureInfo.InvariantCulture)),
        };
        if (entries.Any(entry => entry.Status == "available") && !input.Check && !input.Yes)
            fields.Add(new ResultField("Next", "rl library runner update --all --yes"));
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Runner updates",
                },
                new TableSection(
                    ["Id", "Installed", "Available", "Status", "Detail"], rows)
                {
                    Title = "Update check",
                },
            ]),
            new RunnerUpdateResult(input.Check, entries));
    }

    private async Task<ProductCommandResult> RunnerInstallAsync(
        LibraryRunnerInstallInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        RunnerCatalogEntry? offer = null;
        if (string.IsNullOrWhiteSpace(input.Url))
        {
            try
            {
                offer = RunnerCatalogLoader.Find(options, id);
            }
            catch (ManagedRunnerException exception)
            {
                return ProductCommandResult.Refusal(exception.Code, exception.Message);
            }

            if (offer is null)
            {
                return ProductCommandResult.Refusal(
                    ManagedRunnerErrors.CatalogEntryNotFound,
                    $"'{id}' is not in the pinned catalog. Pass --url and a checksum for a custom runner.");
            }
        }

        var kind = offer?.Kind ?? input.Kind?.Trim().ToLowerInvariant();
        if (kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton))
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.Invalid, "Managed runner kind must be wine or proton.");
        }

        if (offer is null)
        {
            if (input.Sha256 is not null && input.Sha512 is not null)
            {
                return ProductCommandResult.Refusal(
                    ManagedRunnerErrors.Invalid, "Pass only one of --sha256 or --sha512.");
            }

            if (input.Sha256 is null && input.Sha512 is null)
            {
                return ProductCommandResult.Refusal(
                    ManagedRunnerErrors.Invalid,
                    "A custom runner needs --url and --sha256 or --sha512.");
            }
        }

        var url = offer?.Url ?? input.Url!;
        var hash = offer?.Hash ?? input.Sha512 ?? input.Sha256!;
        var algorithm = offer?.HashAlgorithm
            ?? (input.Sha512 is not null ? "sha512" : "sha256");
        var version = offer?.Version ?? input.Version;
        var runnersRoot = ManagedRunnerPaths.Root(options);
        var cacheRoot = ManagedRunnerPaths.Cache(options);
        var destination = Path.Combine(runnersRoot, id);
        var next = offer is not null
            ? $"rl library runner install {id} --yes"
            : RunnerInstallCommand(id, kind, url, hash, algorithm, version, input.Replace);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "runner.install"),
                new("Id", id),
                new("Kind", kind),
                new("Url", url),
                new("Checksum", $"{algorithm} {hash}"),
                new("Destination", destination),
                new("Consent", "Re-run with --yes to download and install this runner."),
                new("Next", next),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Managed runner preview", previewFields),
                new ManagedRunnerActionResult(
                    false, true, "runner.install", id, destination, null, null, null, next));
        }

        var (managed, error) = await InstallManagedAsync(
            id, kind, version, url, hash, algorithm, input.Replace, ct).ConfigureAwait(false);
        if (error is not null)
            return error;

        var fields = new List<ResultField>
        {
            new("Action", "runner.install"),
            new("Id", managed!.Id),
            new("Kind", managed.Kind),
            new("Version", managed.Version),
            new("Root", managed.Root),
            new("Executable", managed.Executable),
            new("Checksum", $"{managed.HashAlgorithm} {managed.Hash}"),
            new("Next", $"rl library profile set <game> <profile> --runner-id {managed.Id}"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Managed runner installed", fields),
            new ManagedRunnerActionResult(
                true, false, "runner.install", managed.Id, managed.Root, managed.Executable,
                null, null, $"rl library profile set <game> <profile> --runner-id {managed.Id}"));
    }

    private async Task<(ManagedRunner? Runner, ProductCommandResult? Error)> InstallManagedAsync(
        string id,
        string kind,
        string? version,
        string url,
        string hash,
        string algorithm,
        bool replace,
        CancellationToken ct)
    {
        var runnersRoot = ManagedRunnerPaths.Root(options);
        var cacheRoot = ManagedRunnerPaths.Cache(options);
        var existing = await managedRunners.GetAsync(id, ct).ConfigureAwait(false);
        if (existing is not null && !replace)
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.Duplicate,
                $"Runner '{id}' is already installed. Pass --replace to reinstall it."));
        }

        ManagedRunner managed;
        try
        {
            managed = await ManagedRunnerInstaller.InstallAsync(
                id,
                kind,
                version,
                url,
                hash,
                algorithm,
                runnersRoot,
                cacheRoot,
                replace,
                ct).ConfigureAwait(false);
        }
        catch (ManagedRunnerException exception)
        {
            return (null, ProductCommandResult.Refusal(exception.Code, exception.Message));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.InstallFailed, exception.Message));
        }

        if (existing is not null)
            await managedRunners.DeleteAsync(id, ct).ConfigureAwait(false);
        if (!await managedRunners.TryAddAsync(managed, ct).ConfigureAwait(false))
        {
            ManagedRunnerInstaller.Remove(managed, runnersRoot);
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.InstallFailed,
                $"Runner '{id}' was extracted but its record could not be written."));
        }

        return (managed, null);
    }

    private static string RunnerInstallCommand(
        string id,
        string kind,
        string url,
        string hash,
        string algorithm,
        string? version,
        bool replace) =>
        "rl library runner install " + id + " --kind " + kind
        + " --url " + LibraryText.Quote(url)
        + (algorithm == "sha512" ? " --sha512 " : " --sha256 ") + hash
        + (version is null ? "" : " --runner-version " + LibraryText.Quote(version))
        + (replace ? " --replace" : "")
        + " --yes";

    private async Task<ProductCommandResult> RunnerRemoveAsync(
        LibraryRunnerRemoveInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var runner = await managedRunners.GetAsync(id, ct).ConfigureAwait(false);
        if (runner is null)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound, $"No managed runner has id '{id}'.");
        }

        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.RemoveConfirmation,
                $"Re-run with --yes to delete managed runner '{id}' from {runner.Root}.");
        }

        var used = (await repository.ListAsync(ct).ConfigureAwait(false))
            .Any(game => game.ProfileList.Any(profile =>
                string.Equals(profile.RunnerId, id, StringComparison.Ordinal)));
        if (used && !input.Force)
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.InUse,
                $"Runner '{id}' is referenced by a library profile. Pass --force to remove it.");
        }

        var runnersRoot = ManagedRunnerPaths.Root(options);
        try
        {
            ManagedRunnerInstaller.Remove(runner, runnersRoot);
        }
        catch (ManagedRunnerException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (!await managedRunners.DeleteAsync(id, ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                ManagedRunnerErrors.RemoveFailed,
                $"Runner '{id}' was deleted but its record could not be removed.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "runner.remove"),
            new("Id", id),
            new("Root", runner.Root),
            new("Next", "rl library runner list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Managed runner removed", fields),
            new ManagedRunnerActionResult(
                true, false, "runner.remove", id, runner.Root, null, null, null,
                "rl library runner list"));
    }

    private async Task<ProductCommandResult> RunnerListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var runners = LibraryRunnerDiscovery.Discover(options).ToList();
        foreach (var managed in await managedRunners.ListAsync(ct).ConfigureAwait(false))
        {
            if (runners.Any(runner => runner.Path.Equals(
                managed.Executable, StringComparison.Ordinal)))
                continue;
            runners.Add(new DiscoveredRunner(
                managed.Id,
                managed.Id,
                managed.Kind,
                managed.Executable,
                "managed",
                managed.Version));
        }

        runners = runners
            .OrderBy(runner => runner.Kind, StringComparer.Ordinal)
            .ThenBy(runner => runner.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(runner => runner.Path, StringComparer.Ordinal)
            .ToList();
        var rows = runners.Select(runner => new[]
        {
            ProductPresentation.Cell(runner.Id, Emphasis.Muted),
            ProductPresentation.Cell(runner.Kind, Emphasis.Info),
            ProductPresentation.Cell(runner.Name),
            ProductPresentation.Cell(runner.Source, Emphasis.Muted),
            ProductPresentation.Cell(runner.Path, Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Runners", runners.Count.ToString(CultureInfo.InvariantCulture)),
            new("Wine", runners.Count(runner => runner.Kind == LibraryRunnerKinds.Wine)
                .ToString(CultureInfo.InvariantCulture)),
            new("Proton", runners.Count(runner => runner.Kind == LibraryRunnerKinds.Proton)
                .ToString(CultureInfo.InvariantCulture)),
            new("Emulators", runners.Count(runner => runner.Kind == LibraryRunnerKinds.Emulator)
                .ToString(CultureInfo.InvariantCulture)),
        };
        if (runners.Count == 0)
            fields.Add(new ResultField(
                "Detail", "No runners were found. Install Wine, Steam Proton or a runner on PATH."));
        var view = new TableSection(
            ["Id", "Kind", "Name", "Source", "Path"], rows)
        {
            Title = "Discovered runners",
        };
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Runners",
                },
                view,
            ]),
            new LibraryRunnerList(runners));
    }

    private async Task<ProductCommandResult> InstallPlanAsync(
        LibraryInstallPlanInput input,
        CancellationToken ct)
    {
        var loaded = LibraryInstallerRecipe.Load(input.Recipe);
        var root = installer.ResolveRoot(loaded, input.InstallDir);
        var plan = await installer.PlanAsync(loaded, root, ct).ConfigureAwait(false);
        return InstallPlanResult(plan);
    }

    private async Task<ProductCommandResult> InstallRunAsync(
        LibraryInstallRunInput input,
        CancellationToken ct)
    {
        var loaded = LibraryInstallerRecipe.Load(input.Recipe);
        var root = installer.ResolveRoot(loaded, input.InstallDir);
        var plan = await installer.PlanAsync(loaded, root, ct).ConfigureAwait(false);
        if (!input.Yes)
            return InstallPreview(plan, "install");

        var result = await installer.RunAsync(loaded, root, ct).ConfigureAwait(false);
        return InstallResult(result);
    }

    private async Task<ProductCommandResult> InstallStatusAsync(
        LibraryInstallStatusInput input,
        CancellationToken ct)
    {
        var state = await installer.StateAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (state is null)
        {
            return ProductCommandResult.Refusal(
                InstallerErrors.NotInstalled,
                $"No installer record for '{input.Id}'. Run 'rl library install plan RECIPE'.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "install.status"),
            new("Recipe", state.RecipeId),
            new("Name", state.Name),
            new("Status", state.Status),
            new("Install root", state.InstallRoot),
            new("Stage", state.StageIndex.ToString(CultureInfo.InvariantCulture)),
            new("Step", state.StepIndex.ToString(CultureInfo.InvariantCulture)),
            new("Progress", $"{state.StepsCompleted}/{state.StepsTotal}"),
            new("Started", state.StartedAt.ToString("u", CultureInfo.InvariantCulture)),
            new("Updated", state.UpdatedAt.ToString("u", CultureInfo.InvariantCulture)),
        };
        if (state.Error is not null)
            fields.Add(new ResultField("Error", state.Error));
        if (state.Status is "failed" or "interrupted")
            fields.Add(new ResultField(
                "Next", $"rl library install repair {state.RecipeId} --yes"));
        return new RichProductResult(
            true, fields, ProductPanel("Installer status", fields),
            new LibraryInstallStatus(
                state.RecipeId,
                state.Name,
                state.InstallRoot,
                state.Status,
                state.StageIndex,
                state.StepIndex,
                state.StepsCompleted,
                state.StepsTotal,
                state.StartedAt,
                state.UpdatedAt,
                state.Error,
                state.RecipePath));
    }

    private async Task<ProductCommandResult> InstallRepairAsync(
        LibraryInstallRepairInput input,
        CancellationToken ct)
    {
        var state = await installer.StateAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (state is null)
        {
            return ProductCommandResult.Refusal(
                InstallerErrors.NotInstalled,
                $"No installer record for '{input.Id}'. Run 'rl library install plan RECIPE'.");
        }

        var loaded = LibraryInstallerRecipe.Load(state.RecipePath);
        var plan = await installer.PlanAsync(loaded, state.InstallRoot, ct).ConfigureAwait(false);
        if (!input.Yes)
            return InstallPreview(plan, "repair");

        var result = await installer.RepairAsync(loaded, state, ct).ConfigureAwait(false);
        return InstallResult(result with { Action = "repair" });
    }

    private static ProductCommandResult InstallPreview(
        LibraryInstallPlan plan,
        string action)
    {
        var target = action == "repair"
            ? plan.RecipeId
            : plan.RecipePath ?? plan.RecipeId;
        var next = $"rl library install {action} {LibraryText.Quote(target)} --yes";
        var fields = InstallPlanFields(plan);
        fields.Add(new ResultField(
            "Consent",
            "Re-run with --yes to execute the stages and write files."));
        fields.Add(new ResultField("Next", next));
        return new RichProductResult(
            true, fields, InstallPlanPanel(plan, "Installer preview"),
            new LibraryInstallResult(
                false, true, action, plan.RecipeId, plan.InstallRoot, "planned",
                0, plan.Stages.Sum(stage => stage.Steps), null, null, null, null, next));
    }

    private static ProductCommandResult InstallPlanResult(LibraryInstallPlan plan)
    {
        var fields = InstallPlanFields(plan);
        return new RichProductResult(
            true, fields, InstallPlanPanel(plan, "Installer plan"), plan);
    }

    private static List<ResultField> InstallPlanFields(LibraryInstallPlan plan)
    {
        var fields = new List<ResultField>
        {
            new("Recipe", plan.RecipeId),
            new("Name", plan.Name),
            new("Install root", plan.InstallRoot),
            new("Stages", plan.StageCount.ToString(CultureInfo.InvariantCulture)),
            new("Payload", plan.PayloadBytes.ToString(CultureInfo.InvariantCulture)),
            new("Network", plan.NetworkBytes.ToString(CultureInfo.InvariantCulture)),
            new("Existing", plan.Existing ? plan.ExistingStatus ?? "yes" : "no"),
        };
        if (plan.Stages.Any(stage => stage.Irreversible))
            fields.Add(new ResultField(
                "Warning", "At least one stage is marked irreversible."));
        return fields;
    }

    private static PresentationView InstallPlanPanel(
        LibraryInstallPlan plan,
        string title)
    {
        var fields = InstallPlanFields(plan)
            .Select(field => PresentedField.Of(field.Label, field.Value))
            .ToArray();
        var rows = plan.Stages.Select(stage => new[]
        {
            ProductPresentation.Cell(
                (stage.Index + 1).ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(stage.Name, Emphasis.Info),
            ProductPresentation.Cell(stage.Steps.ToString(CultureInfo.InvariantCulture)),
            ProductPresentation.Cell(stage.Bytes.ToString(CultureInfo.InvariantCulture)),
            ProductPresentation.Cell(stage.Irreversible ? "yes" : "no",
                stage.Irreversible ? Emphasis.Warning : Emphasis.Muted),
            ProductPresentation.Cell(stage.Consent, Emphasis.Muted),
        }).ToArray();
        return new PresentationView(
        [
            new FieldsSection(fields) { Title = title },
            new TableSection(
                ["#", "Stage", "Steps", "Bytes", "Irreversible", "Consent"], rows)
            {
                Title = "Stages",
            },
        ]);
    }

    private static ProductCommandResult InstallResult(LibraryInstallResult result)
    {
        var fields = new List<ResultField>
        {
            new("Action", result.Action),
            new("Recipe", result.RecipeId),
            new("Status", result.Status),
            new("Install root", result.InstallRoot),
            new("Progress", $"{result.StepsCompleted}/{result.StepsTotal}"),
        };
        if (result.GameId is not null)
            fields.Add(new ResultField("Game", result.GameId));
        if (result.ErrorCode is not null)
            fields.Add(new ResultField("Error code", result.ErrorCode));
        if (result.Error is not null)
            fields.Add(new ResultField("Error", result.Error));
        if (result.Warning is not null)
            fields.Add(new ResultField("Warning", result.Warning));
        if (result.Next is not null)
            fields.Add(new ResultField("Next", result.Next));
        else if (result.Status == "succeeded")
            fields.Add(new ResultField("Next", "rl library list"));
        else
            fields.Add(new ResultField(
                "Next", $"rl library install repair {result.RecipeId} --yes"));
        return new RichProductResult(
            result.Accepted, fields,
            ProductPanel(result.Accepted ? "Installer completed" : "Installer failed", fields),
            result);
    }

    private async Task<ProductCommandResult> ComponentListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var catalog = ComponentCatalogLoader.Load(options);
        var installed = await managedComponents.ListAsync(ct).ConfigureAwait(false);
        var views = new List<ComponentView>();
        foreach (var entry in catalog.Entries)
        {
            var record = installed.FirstOrDefault(component =>
                component.Id.Equals(entry.Id, StringComparison.Ordinal));
            views.Add(new ComponentView(
                entry.Id,
                entry.Kind,
                entry.Version,
                record is not null,
                record?.Files.Count ?? 0,
                record?.Bytes ?? entry.Bytes,
                record?.Root,
                entry.Url));
        }

        foreach (var record in installed.Where(component => catalog.Entries.All(entry =>
            !entry.Id.Equals(component.Id, StringComparison.Ordinal))))
        {
            views.Add(new ComponentView(
                record.Id,
                record.Kind,
                record.Version,
                true,
                record.Files.Count,
                record.Bytes,
                record.Root,
                record.SourceUrl));
        }

        views = views
            .OrderBy(view => view.Kind, StringComparer.Ordinal)
            .ThenBy(view => view.Version, StringComparer.Ordinal)
            .ThenBy(view => view.Id, StringComparer.Ordinal)
            .ToList();
        var rows = views.Select(view => new[]
        {
            ProductPresentation.Cell(view.Id, Emphasis.Muted),
            ProductPresentation.Cell(view.Kind, Emphasis.Info),
            ProductPresentation.Cell(view.Version),
            ProductPresentation.Cell(view.Installed ? "installed" : "available",
                view.Installed ? Emphasis.Positive : Emphasis.Muted),
            ProductPresentation.Cell(
                view.Files == 0 ? "—" : view.Files.ToString(CultureInfo.InvariantCulture),
                Emphasis.Muted),
            ProductPresentation.Cell(view.Root ?? "not downloaded", Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Components", views.Count.ToString(CultureInfo.InvariantCulture)),
            new("Installed", views.Count(view => view.Installed)
                .ToString(CultureInfo.InvariantCulture)),
            new("DXVK", views.Count(view => view.Kind == ComponentKinds.Dxvk)
                .ToString(CultureInfo.InvariantCulture)),
            new("VKD3D", views.Count(view => view.Kind == ComponentKinds.Vkd3d)
                .ToString(CultureInfo.InvariantCulture)),
        };
        var table = new TableSection(
            ["Id", "Kind", "Version", "State", "Files", "Path"], rows)
        {
            Title = "DXVK and VKD3D components",
        };
        var view = new PresentationView(
        [
            new FieldsSection(
                fields.Select(field => PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = "Components",
            },
            table,
        ]);
        return new RichProductResult(
            true, fields, view,
            new ComponentListResult(views, views.Count(item => item.Installed)));
    }

    private async Task<ProductCommandResult> ComponentInstallAsync(
        LibraryComponentInstallInput input,
        CancellationToken ct)
    {
        var entry = ComponentCatalogLoader.Resolve(options, input.Id);
        if (entry is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.CatalogEntryNotFound,
                $"No DXVK/VKD3D catalog entry matches '{input.Id}'. Run 'rl library component list'.");
        }

        var existing = await managedComponents.GetAsync(entry.Id, ct).ConfigureAwait(false);
        if (existing is not null && !input.Replace)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Duplicate,
                $"Component '{entry.Id}' is already downloaded. Pass --replace to reinstall it.");
        }

        var bytes = entry.Bytes.ToString(CultureInfo.InvariantCulture);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.install"),
                new("Id", entry.Id),
                new("Kind", entry.Kind),
                new("Version", entry.Version),
                new("URL", entry.Url),
                new("Bytes", bytes),
                new("Consent", "Re-run with --yes to download and verify the component."),
                new("Next", $"rl library component install {entry.Id} --yes"),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.install", entry.Kind, entry.Id, null, null,
                    null, 0, entry.Bytes, null, null, null,
                    $"rl library component install {entry.Id} --yes"));
        }

        ManagedComponent component;
        try
        {
            component = await ManagedComponentInstaller.InstallAsync(
                entry.Id,
                entry.Kind,
                entry.Version,
                entry.Url,
                entry.Hash,
                entry.HashAlgorithm,
                ManagedComponentPaths.Root(options),
                ManagedComponentPaths.Cache(options),
                input.Replace,
                ct).ConfigureAwait(false);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        try
        {
            if (existing is null)
            {
                if (!await managedComponents.TryAddAsync(component, ct).ConfigureAwait(false))
                {
                    throw new ComponentException(
                        ComponentErrors.Duplicate,
                        $"Component '{entry.Id}' appeared while it was being installed.");
                }
            }
            else
            {
                await managedComponents.SaveAsync(component, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is ComponentException or IOException
            or UnauthorizedAccessException)
        {
            try
            {
                ManagedComponentInstaller.Remove(
                    component, ManagedComponentPaths.Root(options));
            }
            catch (ComponentException)
            {
                // The install record was not written; the directory cleanup is best effort.
            }

            return ProductCommandResult.Refusal(
                ComponentErrors.InstallFailed,
                $"The component was downloaded but its record could not be written: {exception.Message}");
        }

        var fields = new List<ResultField>
        {
            new("Action", "component.install"),
            new("Id", component.Id),
            new("Kind", component.Kind),
            new("Version", component.Version),
            new("Files", component.Files.Count.ToString(CultureInfo.InvariantCulture)),
            new("Bytes", component.Bytes.ToString(CultureInfo.InvariantCulture)),
            new("Root", component.Root),
            new("Next", "rl library component list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component installed", fields),
            new ManagedComponentActionResult(
                true, false, "component.install", component.Kind, component.Id, null, null,
                null, component.Files.Count, component.Bytes, null, null, null,
                "rl library component list"));
    }

    private async Task<ProductCommandResult> ComponentRemoveAsync(
        LibraryComponentRemoveInput input,
        CancellationToken ct)
    {
        var components = await managedComponents.ListAsync(ct).ConfigureAwait(false);
        var component = components.FirstOrDefault(item =>
            item.Id.Equals(input.Id, StringComparison.Ordinal));
        if (component is null)
        {
            var kind = ComponentKinds.Normalize(input.Id);
            component = ComponentKinds.IsKnown(kind)
                ? components.Where(item => item.Kind == kind)
                    .OrderByDescending(item => VersionKey(item.Version))
                    .FirstOrDefault()
                : null;
        }

        if (component is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.NotFound,
                $"Managed component '{input.Id}' is not downloaded. Run 'rl library component list'.");
        }

        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.remove"),
                new("Id", component.Id),
                new("Kind", component.Kind),
                new("Version", component.Version),
                new("Root", component.Root),
                new("Consent", "Re-run with --yes to delete the managed component copy."),
                new("Next", $"rl library component remove {component.Id} --yes"),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component remove preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.remove", component.Kind, component.Id, null, null,
                    null, component.Files.Count, component.Bytes, null, null, null,
                    $"rl library component remove {component.Id} --yes"));
        }

        try
        {
            ManagedComponentInstaller.Remove(
                component, ManagedComponentPaths.Root(options));
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (!await managedComponents.DeleteAsync(component.Id, ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.RemoveFailed,
                $"Component '{component.Id}' was deleted but its record could not be removed.");
        }

        var fields = new List<ResultField>
        {
            new("Action", "component.remove"),
            new("Id", component.Id),
            new("Kind", component.Kind),
            new("Root", component.Root),
            new("Next", "rl library component list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component removed", fields),
            new ManagedComponentActionResult(
                true, false, "component.remove", component.Kind, component.Id, null, null,
                null, component.Files.Count, component.Bytes, null, null, null,
                "rl library component list"));
    }

    private async Task<ProductCommandResult> ComponentApplyAsync(
        LibraryComponentApplyInput input,
        CancellationToken ct)
    {
        var kind = ComponentKinds.Normalize(input.Kind);
        if (!ComponentKinds.IsKnown(kind))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid, "Component kind must be dxvk or vkd3d.");
        }

        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        if (string.IsNullOrWhiteSpace(profile.Prefix))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.PrefixMissing,
                "The selected profile has no prefix. Set --prefix before applying a component.");
        }

        if (LibraryRunner.Kind(profile) is not (LibraryRunnerKinds.Wine
            or LibraryRunnerKinds.Proton))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.PrefixUnsupported,
                "DXVK/VKD3D components require a wine or proton profile.");
        }

        PrefixLayout layout;
        try
        {
            layout = PrefixComponents.ReadLayout(profile.Prefix);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var installed = await managedComponents.ListAsync(ct).ConfigureAwait(false);
        ManagedComponent? component;
        if (!string.IsNullOrWhiteSpace(input.Component))
        {
            component = installed.FirstOrDefault(item =>
                item.Id.Equals(input.Component.Trim(), StringComparison.Ordinal));
        }
        else
        {
            component = installed.Where(item => item.Kind == kind)
                .OrderByDescending(item => VersionKey(item.Version))
                .FirstOrDefault();
        }

        if (component is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.NotFound,
                $"No {kind} component is downloaded. Run 'rl library component install {kind} --yes'.");
        }

        if (component.Kind != kind)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid,
                $"Component '{component.Id}' is {component.Kind}, not {kind}.");
        }

        PrefixComponentRecord? existing;
        try
        {
            existing = PrefixComponents.Find(layout.Prefix, kind);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (existing is not null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.AlreadyApplied,
                $"{kind} is already applied to this prefix. Run 'rl library component revert "
                + $"{id} {kind} --yes' first.");
        }

        var selected = component.Files
            .Where(file => layout.Destination(file.Arch) is not null)
            .ToArray();
        if (selected.Length == 0)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.PrefixUnsupported,
                $"No {kind} files match the {layout.Arch} prefix.");
        }

        var previous = new Dictionary<string, string?>(StringComparer.Ordinal);
        var next = new Dictionary<string, string>(
            profile.DllOverridesOrEmpty, StringComparer.Ordinal);
        foreach (var file in selected)
        {
            var dll = Path.GetFileNameWithoutExtension(file.Name);
            if (!previous.ContainsKey(dll))
            {
                previous[dll] = profile.DllOverridesOrEmpty.TryGetValue(dll, out var value)
                    ? value
                    : null;
            }

            next[dll] = PrefixComponents.OverrideValue;
        }

        var appliedOverrides = selected
            .Select(file => Path.GetFileNameWithoutExtension(file.Name))
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => PrefixComponents.OverrideValue, StringComparer.Ordinal);
        var applyCommand = ComponentApplyCommand(id, kind, profile.Id, component.Id);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.apply"),
                new("Game", game.Name),
                new("Profile", profile.Id),
                new("Prefix", layout.Prefix),
                new("Arch", layout.Arch),
                new("Component", component.Id),
                new("Files", selected.Length.ToString(CultureInfo.InvariantCulture)),
                new("Overrides", JoinOverrides(appliedOverrides)),
                new("Consent", "Re-run with --yes to copy DLLs and update the profile."),
                new("Next", applyCommand),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component apply preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.apply", kind, component.Id, id, profile.Id,
                    layout.Prefix, selected.Length, component.Bytes, null, null, null,
                    applyCommand));
        }

        var updated = await UpdateProfileAsync(
            id,
            profile.Id,
            current => current with { DllOverrides = next },
            ct).ConfigureAwait(false);
        if (updated is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.ApplyFailed,
                "The profile could not be updated before applying the component.");
        }

        PrefixComponentRecord record;
        try
        {
            record = PrefixComponents.Apply(layout, component, previous, appliedOverrides);
        }
        catch (ComponentException exception)
        {
            await RestoreOverridesAsync(
                id, profile.Id, previous, appliedOverrides, ct).ConfigureAwait(false);
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var refreshed = await repository.GetAsync(id, ct).ConfigureAwait(false) ?? game;
        var refreshedProfile = refreshed.FindProfile(profile.Id) ?? profile;
        var status = new PrefixComponentStatus(
            id,
            profile.Id,
            layout.Prefix,
            true,
            true,
            layout.Arch,
            PrefixComponents.Status(layout.Prefix),
            OverrideLines(next),
            $"{record.Version} {kind} applied to the {layout.Arch} prefix.");
        var fields = new List<ResultField>
        {
            new("Action", "component.apply"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", layout.Prefix),
            new("Arch", layout.Arch),
            new("Component", component.Id),
            new("Files", record.Files.Count.ToString(CultureInfo.InvariantCulture)),
            new("Overrides", JoinOverrides(appliedOverrides)),
            new("Next", ComponentStatusCommand(id, refreshedProfile.Id)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component applied", fields), status);
    }

    private async Task<ProductCommandResult> ComponentRevertAsync(
        LibraryComponentRevertInput input,
        CancellationToken ct)
    {
        var kind = ComponentKinds.Normalize(input.Kind);
        if (!ComponentKinds.IsKnown(kind))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.Invalid, "Component kind must be dxvk or vkd3d.");
        }

        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        if (string.IsNullOrWhiteSpace(profile.Prefix))
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.PrefixMissing,
                "The selected profile has no prefix.");
        }

        PrefixLayout layout;
        try
        {
            layout = PrefixComponents.ReadLayout(profile.Prefix);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        PrefixComponentRecord? existing;
        try
        {
            existing = PrefixComponents.Find(layout.Prefix, kind);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        if (existing is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.NotApplied,
                $"{kind} is not applied to this prefix.");
        }

        var revertCommand = ComponentRevertCommand(id, kind, profile.Id);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "component.revert"),
                new("Game", game.Name),
                new("Profile", profile.Id),
                new("Prefix", layout.Prefix),
                new("Component", existing.ComponentId),
                new("Files", existing.Files.Count.ToString(CultureInfo.InvariantCulture)),
                new("Consent", "Re-run with --yes to restore the previous DLLs."),
                new("Next", revertCommand),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Component revert preview", previewFields),
                new ManagedComponentActionResult(
                    false, true, "component.revert", kind, existing.ComponentId, id, profile.Id,
                    layout.Prefix, existing.Files.Count, 0, null, null, null, revertCommand));
        }

        PrefixComponentRecord record;
        try
        {
            record = PrefixComponents.Revert(layout.Prefix, kind);
        }
        catch (ComponentException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var restored = await RestoreOverridesAsync(
            id,
            profile.Id,
            record.PreviousOverrides,
            record.AppliedOverrides,
            ct).ConfigureAwait(false);
        if (restored is null)
        {
            return ProductCommandResult.Refusal(
                ComponentErrors.RevertFailed,
                "DLL files were restored, but the profile overrides could not be updated.");
        }

        var restoredProfile = restored.FindProfile(profile.Id) ?? profile;
        var status = new PrefixComponentStatus(
            id,
            profile.Id,
            layout.Prefix,
            true,
            true,
            layout.Arch,
            PrefixComponents.Status(layout.Prefix),
            OverrideLines(restoredProfile.DllOverridesOrEmpty),
            $"{record.Version} {kind} reverted from the {layout.Arch} prefix.");
        var fields = new List<ResultField>
        {
            new("Action", "component.revert"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", layout.Prefix),
            new("Component", record.ComponentId),
            new("Files", record.Files.Count.ToString(CultureInfo.InvariantCulture)),
            new("Next", ComponentStatusCommand(id, profile.Id)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Component reverted", fields), status);
    }

    private async Task<ProductCommandResult> ComponentStatusAsync(
        LibraryComponentStatusInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        var overrides = OverrideLines(profile.DllOverridesOrEmpty);
        var prefix = profile.Prefix;
        var status = new PrefixComponentStatus(
            id,
            profile.Id,
            prefix,
            false,
            false,
            null,
            [],
            overrides,
            "No prefix is configured for this profile.");
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            var fullPrefix = Path.GetFullPath(prefix);
            var prefixExists = Directory.Exists(fullPrefix);
            status = new PrefixComponentStatus(
                id,
                profile.Id,
                fullPrefix,
                prefixExists,
                false,
                null,
                [],
                overrides,
                prefixExists
                    ? $"The prefix is not initialized: {fullPrefix}."
                    : $"The prefix does not exist: {fullPrefix}.");
            if (prefixExists)
            {
                try
                {
                    var layout = PrefixComponents.ReadLayout(fullPrefix);
                    IReadOnlyList<PrefixComponentView> components;
                    string summary;
                    try
                    {
                        components = PrefixComponents.Status(layout.Prefix);
                        summary = components.Count == 0
                            ? "The prefix is initialized; no DXVK/VKD3D component is applied."
                            : $"{components.Count} component(s) applied to the {layout.Arch} prefix.";
                    }
                    catch (ComponentException exception)
                    {
                        components = [];
                        summary = $"The prefix is initialized, but the component manifest is "
                            + $"unreadable: {exception.Message}";
                    }

                    status = new PrefixComponentStatus(
                        id,
                        profile.Id,
                        layout.Prefix,
                        true,
                        true,
                        layout.Arch,
                        components,
                        overrides,
                        summary);
                }
                catch (ComponentException exception)
                {
                    status = new PrefixComponentStatus(
                        id,
                        profile.Id,
                        fullPrefix,
                        true,
                        false,
                        null,
                        [],
                        overrides,
                        exception.Message);
                }
            }
        }

        var rows = status.Components.Select(component => new[]
        {
            ProductPresentation.Cell(component.Kind, Emphasis.Info),
            ProductPresentation.Cell(component.ComponentId, Emphasis.Muted),
            ProductPresentation.Cell(component.Version),
            ProductPresentation.Cell(
                component.Files.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(
                component.AppliedAt.ToString("u", CultureInfo.InvariantCulture),
                Emphasis.Muted),
        }).ToArray();
        var fields = new List<ResultField>
        {
            new("Action", "component.status"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", status.Prefix ?? "none"),
            new("Arch", status.Arch ?? "unknown"),
            new("Initialized", status.Initialized ? "yes" : "no"),
            new("Components", status.Components.Count.ToString(CultureInfo.InvariantCulture)),
            new("DLL overrides", JoinOverrides(status.DllOverrides)),
            new("State", status.Summary),
        };
        var view = new PresentationView(
        [
            new FieldsSection(
                fields.Select(field => PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = "Prefix components",
            },
            new TableSection(
                ["Kind", "Component", "Version", "Files", "Applied"], rows)
            {
                Title = "Installed components",
            },
        ]);
        return new RichProductResult(true, fields, view, status);
    }

    private async Task<LocalGame?> UpdateProfileAsync(
        string id,
        string profileId,
        Func<LocalLaunchProfile, LocalLaunchProfile> update,
        CancellationToken ct)
    {
        var updated = await repository.UpdateAsync(
            id,
            game =>
            {
                var current = game.FindProfile(profileId);
                if (current is null)
                    return game;
                var replacement = update(current);
                return game with
                {
                    Profiles = game.ProfileList
                        .Select(profile => profile.Id.Equals(current.Id, StringComparison.Ordinal)
                            ? replacement
                            : profile)
                        .ToArray(),
                };
            },
            ct).ConfigureAwait(false);
        return updated?.FindProfile(profileId) is null ? null : updated;
    }

    private Task<LocalGame?> RestoreOverridesAsync(
        string id,
        string profileId,
        IReadOnlyDictionary<string, string?> previous,
        IReadOnlyDictionary<string, string> applied,
        CancellationToken ct) =>
        UpdateProfileAsync(
            id,
            profileId,
            profile =>
            {
                var overrides = new Dictionary<string, string>(
                    profile.DllOverridesOrEmpty, StringComparer.Ordinal);
                foreach (var (dll, value) in applied)
                {
                    if (!overrides.TryGetValue(dll, out var current)
                        || !current.Equals(value, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (previous.TryGetValue(dll, out var before) && before is not null)
                        overrides[dll] = before;
                    else
                        overrides.Remove(dll);
                }

                return profile with
                {
                    DllOverrides = overrides.Count == 0 ? null : overrides,
                };
            },
            ct);

    private static string ComponentApplyCommand(
        string id,
        string kind,
        string profileId,
        string componentId) =>
        $"rl library component apply {id} {kind} --profile {profileId} "
        + $"--component {componentId} --yes";

    private static string ComponentRevertCommand(
        string id,
        string kind,
        string profileId) =>
        $"rl library component revert {id} {kind} --profile {profileId} --yes";

    private static string ComponentStatusCommand(string id, string profileId) =>
        $"rl library component status {id} --profile {profileId}";

    private static IReadOnlyList<string> OverrideLines(
        IReadOnlyDictionary<string, string> overrides) =>
        overrides
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value)
            .ToArray();

    private static string JoinOverrides(IReadOnlyDictionary<string, string> overrides) =>
        overrides.Count == 0
            ? "none"
            : string.Join(
                ';',
                overrides.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + pair.Value));

    private static string JoinOverrides(IReadOnlyList<string> overrides) =>
        overrides.Count == 0 ? "none" : string.Join(", ", overrides);

    private static long VersionKey(string version) =>
        Version.TryParse(version, out var parsed)
            ? parsed.Major * 100_000_000L + parsed.Minor * 1_000_000L + parsed.Build
            : 0;

    private async Task<ProductCommandResult> PrefixInitAsync(
        LibraryPrefixInitInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        if (string.IsNullOrWhiteSpace(profile.Prefix))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.PrefixMissing,
                "The selected profile has no prefix. Set --prefix before initializing it.");
        }

        if (LibraryRunner.Kind(profile) != LibraryRunnerKinds.Wine)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.PrefixUnsupported,
                "Only a wine profile can be initialized with wineboot.");
        }

        var spec = LibraryRunner.BuildPrefixInit(profile);
        var status = LibraryPresentation.StatusOf(game, profile);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "prefix.init"),
                new("Profile", profile.Id),
                new("Prefix", profile.Prefix),
                new("Command", spec.Display),
                new("Consent", "Re-run with --yes to create and initialize the prefix."),
                new("Next", PrefixInitCommand(id, profile.Id)),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Wine prefix preview", previewFields),
                new LocalGameActionResult(
                    false, true, "prefix.init", id, profile.Id, null, spec.Display,
                    null, null, null, PrefixInitCommand(id, profile.Id), status));
        }

        string? processId;
        int exitCode;
        try
        {
            Directory.CreateDirectory(profile.Prefix);
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return PrefixFailure(
                    id, profile, spec, "The operating system did not start wineboot.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
            if (!process.WaitForExit(120_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is
                    InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The timeout diagnostic remains the useful result.
                }

                return PrefixFailure(
                    id, profile, spec, "wineboot did not finish within 120 seconds.");
            }

            exitCode = process.ExitCode;
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException
            or UnauthorizedAccessException)
        {
            return PrefixFailure(id, profile, spec, exception.Message);
        }

        if (exitCode != 0)
        {
            return PrefixFailure(
                id, profile, spec, $"wineboot exited with code {exitCode}.");
        }

        var refreshed = await repository.GetAsync(id, ct).ConfigureAwait(false) ?? game;
        var refreshedProfile = refreshed.FindProfile(profile.Id) ?? profile;
        var refreshedStatus = LibraryPresentation.StatusOf(refreshed, refreshedProfile);
        var fields = new List<ResultField>
        {
            new("Action", "prefix.init"),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix),
            new("Process id", processId),
            new("Command", spec.Display),
            new("State", "wineboot completed; the prefix exists."),
            new("Next", LibraryPresentation.StatusCommand(refreshed, refreshedProfile)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Wine prefix initialized", fields),
            new LocalGameActionResult(
                true, false, "prefix.init", id, profile.Id, processId, spec.Display,
                null, null, null, LibraryPresentation.StatusCommand(refreshed, refreshedProfile),
                refreshedStatus));
    }

    private static ProductCommandResult PrefixFailure(
        string id,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        string error)
    {
        var fields = new List<ResultField>
        {
            new("Action", "prefix.init"),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.PrefixFailed),
            new("Error", error),
        };
        return new RichProductResult(
            false, fields, ProductPanel("Wine prefix refused", fields),
            new LocalGameActionResult(
                false, false, "prefix.init", id, profile.Id, null, spec.Display,
                LocalGameErrors.PrefixFailed, error, null, null, null));
    }

    private static string PrefixInitCommand(string id, string profileId) =>
        $"rl library prefix init {id} --profile {profileId} --yes";

    private async Task<ProductCommandResult> PrefixWinetricksAsync(
        LibraryPrefixWinetricksInput input,
        CancellationToken ct)
    {
        var game = await repository.GetAsync(input.Id.Trim(), ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(input.Id.Trim());
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");
        if (PrefixTools.Validate(profile, requireWine: true) is { } invalid)
            return ProductCommandResult.Refusal(invalid.Code, invalid.Message);

        IReadOnlyList<string> verbs;
        try
        {
            verbs = LibraryText.Split(input.Verbs);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        if (verbs.Count == 0)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "At least one winetricks verb is required.");
        }

        var winetricks = PrefixTools.FindWinetricks(options);
        if (winetricks is null)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ToolMissing,
                "winetricks was not found on PATH. Install winetricks or set RL_WINETRICKS.");
        }

        var spec = LibraryRunner.BuildWinetricks(profile, verbs, winetricks);
        var next = PrefixToolCommand(game.Id, profile.Id, "winetricks", input.Verbs);
        if (!input.Yes)
        {
            return PrefixToolPreview(
                game, profile, "winetricks", spec, next,
                "Re-run with --yes to run winetricks.");
        }

        string? processId;
        int exitCode;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return PrefixToolFailure(
                    game, profile, "winetricks", spec, null,
                    "The operating system did not start winetricks.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return PrefixToolFailure(
                game, profile, "winetricks", spec, null, exception.Message);
        }

        if (exitCode != 0)
        {
            return PrefixToolFailure(
                game, profile, "winetricks", spec, processId,
                $"winetricks exited with code {exitCode}.", exitCode);
        }

        var fields = new List<ResultField>
        {
            new("Action", "prefix.winetricks"),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Verbs", string.Join(' ', verbs)),
            new("Process id", processId),
            new("Exit code", exitCode.ToString(CultureInfo.InvariantCulture)),
            new("Command", spec.Display),
            new("Next", LibraryPresentation.StatusCommand(game, profile)),
        };
        return new RichProductResult(
            true, fields, ProductPanel("winetricks finished", fields),
            new PrefixToolResult(
                "prefix.winetricks", game.Id, profile.Id, "winetricks", profile.Prefix,
                spec.Display, false, processId, exitCode, null, null,
                LibraryPresentation.StatusCommand(game, profile)));
    }

    private async Task<ProductCommandResult> PrefixGuiToolAsync(
        string id,
        string? profileId,
        string tool,
        string? file,
        bool yes,
        CancellationToken ct)
    {
        var game = await repository.GetAsync(id.Trim(), ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id.Trim());
        var profile = game.FindProfile(profileId);
        if (profile is null)
            return ProfileNotFound(profileId ?? "");
        if (PrefixTools.Validate(profile, requireWine: false) is { } invalid)
            return ProductCommandResult.Refusal(invalid.Code, invalid.Message);

        string? expandedFile = null;
        if (!string.IsNullOrWhiteSpace(file))
        {
            expandedFile = LibraryText.ExpandPath(file);
            if (!File.Exists(expandedFile))
            {
                return ProductCommandResult.Refusal(
                    LocalGameErrors.Invalid, $"Registry file not found: {expandedFile}.");
            }
        }

        var spec = LibraryRunner.BuildTool(profile, tool, expandedFile);
        var next = PrefixToolCommand(game.Id, profile.Id, tool, expandedFile);
        if (!yes)
        {
            return PrefixToolPreview(
                game, profile, tool, spec, next,
                $"Re-run with --yes to start {tool}.");
        }

        string processId;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return PrefixToolFailure(
                    game, profile, tool, spec, null,
                    "The operating system did not start the tool.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return PrefixToolFailure(game, profile, tool, spec, null, exception.Message);
        }

        var fields = new List<ResultField>
        {
            new("Action", "prefix." + tool),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Process id", processId),
            new("Command", spec.Display),
            new("Process", "started; the configuration window owns its lifetime."),
            new("Next", LibraryPresentation.StatusCommand(game, profile)),
        };
        return new RichProductResult(
            true, fields, ProductPanel(tool + " started", fields),
            new PrefixToolResult(
                "prefix." + tool, game.Id, profile.Id, tool, profile.Prefix,
                spec.Display, false, processId, null, null, null,
                LibraryPresentation.StatusCommand(game, profile)));
    }

    private static ProductCommandResult PrefixToolPreview(
        LocalGame game,
        LocalLaunchProfile profile,
        string tool,
        LocalLaunchSpec spec,
        string next,
        string consent)
    {
        var fields = new List<ResultField>
        {
            new("Action", "prefix." + tool),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Command", spec.Display),
            new("Consent", consent),
            new("Next", next),
        };
        return new RichProductResult(
            true, fields, ProductPanel(tool + " preview", fields),
            new PrefixToolResult(
                "prefix." + tool, game.Id, profile.Id, tool, profile.Prefix,
                spec.Display, true, null, null, null, null, next));
    }

    private static ProductCommandResult PrefixToolFailure(
        LocalGame game,
        LocalLaunchProfile profile,
        string tool,
        LocalLaunchSpec spec,
        string? processId,
        string error,
        int? exitCode = null)
    {
        var fields = new List<ResultField>
        {
            new("Action", "prefix." + tool),
            new("Game", game.Name),
            new("Profile", profile.Id),
            new("Prefix", profile.Prefix ?? "none"),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.ToolFailed),
            new("Error", error),
        };
        if (exitCode is not null)
            fields.Add(new ResultField(
                "Exit code", exitCode.Value.ToString(CultureInfo.InvariantCulture)));
        return new RichProductResult(
            false, fields, ProductPanel(tool + " failed", fields),
            new PrefixToolResult(
                "prefix." + tool, game.Id, profile.Id, tool, profile.Prefix,
                spec.Display, false, processId, exitCode, LocalGameErrors.ToolFailed,
                error, null));
    }

    private static string StopCommand(string id, string sessionId) =>
        $"rl library stop {id} --session {sessionId} --yes";

    private static string PrefixToolCommand(
        string id,
        string profileId,
        string tool,
        string? argument)
    {
        var suffix = string.IsNullOrWhiteSpace(argument)
            ? ""
            : tool == "regedit"
                ? " --file " + LibraryText.Quote(argument)
                : " " + LibraryText.Quote(argument);
        return $"rl library prefix {tool} {id}{suffix} --profile {profileId} --yes";
    }

    private async Task<ProductCommandResult> ExportAsync(
        LibraryExportInput input,
        CancellationToken ct)
    {
        var path = Path.GetFullPath(LibraryText.ExpandPath(input.Output));
        if (File.Exists(path) && !input.Yes)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ExportConfirmation,
                $"'{path}' already exists. Re-run with --yes to overwrite it.");
        }

        var games = await repository.ListAsync(ct).ConfigureAwait(false);
        var document = new LibraryExport(ExportSchemaVersion, games);
        var directory = Path.GetDirectoryName(path);
        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("n");
            try
            {
                await File.WriteAllTextAsync(
                    temporary,
                    JsonSerializer.Serialize(document, ExportJson),
                    ct).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: input.Yes);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ProductCommandResult.Failure($"Could not write '{path}': {exception.Message}");
        }

        var fields = new List<ResultField>
        {
            new("Action", "export"),
            new("Games", games.Count.ToString(CultureInfo.InvariantCulture)),
            new("File", path),
            new("Next", $"rl library import --from rook --file {LibraryText.Quote(path)} --yes"),
        };
        return new RichProductResult(
            true, fields, ProductPresentation.Panel("Local library exported", fields), document);
    }

    private async Task<ProductCommandResult> ImportAsync(
        LibraryImportInput input,
        CancellationToken ct)
    {
        var source = input.From.Trim().ToLowerInvariant();
        if (!LibraryImportSources.IsKnown(source))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ImportSourceInvalid,
                "Use --from " + LibraryImportSources.List().Replace(", rook", " or rook") + ".");
        }

        IReadOnlyList<LibraryImportCandidate> candidates;
        string? detail = null;
        try
        {
            if (source == RookSource)
            {
                if (string.IsNullOrWhiteSpace(input.File))
                {
                    return ProductCommandResult.Refusal(
                        LocalGameErrors.ImportSourceMissing,
                        "--from rook needs --file with a document written by 'rl library export'.");
                }

                candidates = ReadRookExport(input.File);
            }
            else
            {
                candidates = LibraryImportSources.Discover(source, options);
            }
        }
        catch (LibraryImportException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.ImportFailed, exception.Message);
        }

        var existing = (await repository.ListAsync(ct).ConfigureAwait(false))
            .Select(game => game.Id)
            .ToHashSet(StringComparer.Ordinal);
        var entries = new List<LibraryImportEntry>(candidates.Count);
        var imported = 0;
        var skipped = 0;
        foreach (var candidate in candidates)
        {
            var game = candidate.Game;
            if (!IsImportable(game))
            {
                skipped++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "skipped",
                    candidate.Detail ?? "The recipe is missing a valid id, name or launch profile."));
                continue;
            }

            if (!existing.Add(game.Id))
            {
                skipped++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "skipped",
                    "An entry with this id already exists; import never overwrites."));
                continue;
            }

            if (!input.Yes)
            {
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "preview",
                    ImportDetail(game, candidate.Detail)));
                continue;
            }

            try
            {
                if (!await repository.TryAddAsync(game, ct).ConfigureAwait(false))
                {
                    skipped++;
                    entries.Add(new LibraryImportEntry(
                        game.Id, game.Name, source, "skipped",
                        "An entry with this id already exists; import never overwrites."));
                    continue;
                }

                imported++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "imported",
                    ImportDetail(game, candidate.Detail)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                skipped++;
                entries.Add(new LibraryImportEntry(
                    game.Id, game.Name, source, "failed", exception.Message));
            }
        }

        var rows = entries
            .Select(entry => new[]
            {
                ProductPresentation.Cell(entry.Id, Emphasis.Muted),
                ProductPresentation.Cell(entry.Name),
                ProductPresentation.Cell(
                    entry.Status,
                    entry.Status is "failed" or "skipped"
                        ? Emphasis.Warning
                        : entry.Status == "imported"
                            ? Emphasis.Positive
                            : Emphasis.Muted),
                ProductPresentation.Cell(entry.Detail ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var table = new TableSection(
            ["Id", "Game", "Status", "Detail"], rows)
        {
            Title = input.Yes ? "Imported local games" : "Import preview",
        };
        var fields = new List<ResultField>
        {
            new("Source", source),
            new("Found", candidates.Count.ToString(CultureInfo.InvariantCulture)),
        };
        if (input.Yes)
        {
            fields.Add(new ResultField("Imported", imported.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Skipped", skipped.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Next", "rl library list"));
        }
        else
        {
            var ready = entries.Count(entry => entry.Status == "preview");
            fields.Add(new ResultField("Ready", ready.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField("Skipped", skipped.ToString(CultureInfo.InvariantCulture)));
            fields.Add(new ResultField(
                "Consent", "Re-run with --yes to write these recipes. The source is not modified."));
            fields.Add(new ResultField("Next", source == RookSource
                ? $"rl library import --from rook --file {LibraryText.Quote(input.File!)} --yes"
                : $"rl library import --from {source} --yes"));
        }

        detail ??= source == SteamShortcutImport.Source && candidates.Count == 0
            ? "No non-Steam shortcuts were found. Use --from steam-apps for installed Steam apps."
            : source == SteamAppImport.Source && candidates.Count == 0
                ? "Steam has no installed apps to import."
                : source == HeroicImport.Source && candidates.Count == 0
                    ? "Heroic has no installed games in its store caches."
                    : source == GogImport.Source && candidates.Count == 0
                        ? "No installed GOG manifests were found."
                        : source == BottlesImport.Source && candidates.Count == 0
                            ? "No Bottles external programs were found."
                            : source == RetroArchImport.Source && candidates.Count == 0
                                ? "No RetroArch playlists were found."
                                : source == RookSource && candidates.Count == 0
                                    ? "The export contains no games."
                                    : null;
        if (detail is not null)
            fields.Add(new ResultField("Detail", detail));
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Import",
                },
                table,
            ]),
            new LibraryImportResult(source, candidates.Count, imported, skipped, entries, detail));
    }

    private async Task<ProductCommandResult> RunningAsync(CancellationToken ct) =>
        await SessionListAsync(true, null, ct).ConfigureAwait(false);

    private async Task<ProductCommandResult> SessionsAsync(
        LibrarySessionsInput input,
        CancellationToken ct) =>
        await SessionListAsync(false, input.Game, ct).ConfigureAwait(false);

    private async Task<ProductCommandResult> SessionListAsync(
        bool runningOnly,
        string? game,
        CancellationToken ct)
    {
        var all = await sessions.ReconcileAsync(ct).ConfigureAwait(false);
        var filtered = all
            .Where(session => !runningOnly
                || session.State is LocalSessionStates.Starting or LocalSessionStates.Running)
            .Where(session => string.IsNullOrWhiteSpace(game)
                || session.GameId.Equals(game.Trim(), StringComparison.Ordinal))
            .ToArray();
        var views = filtered.Select(session => new LibrarySessionView(
            session.Id,
            session.GameId,
            session.ProfileId,
            session.ProfileName,
            session.State,
            session.State is LocalSessionStates.Starting or LocalSessionStates.Running,
            session.ProcessId,
            session.StartedAt,
            session.EndedAt,
            session.ExitCode,
            session.PlaytimeSeconds,
            session.Command,
            session.Error)).ToArray();
        var fields = new List<ResultField>
        {
            new("Sessions", views.Length.ToString(CultureInfo.InvariantCulture)),
            new("Running", views.Count(view => view.Running)
                .ToString(CultureInfo.InvariantCulture)),
            new("Playtime", LibraryPresentation.Playtime(
                views.Sum(view => view.PlaytimeSeconds))),
        };
        if (views.Length == 0)
        {
            fields.Add(new ResultField(
                "Detail",
                runningOnly
                    ? "No supervised game session is running."
                    : "No supervised game session has been recorded."));
        }

        var rows = views.Select(view => new[]
        {
            ProductPresentation.Cell(view.State,
                view.Running ? Emphasis.Positive : Emphasis.Muted),
            ProductPresentation.Cell(view.GameId, Emphasis.Info),
            ProductPresentation.Cell(view.ProfileId, Emphasis.Muted),
            ProductPresentation.Cell(
                view.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "—",
                Emphasis.Muted),
            ProductPresentation.Cell(
                view.StartedAt.ToString("u", CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(
                view.PlaytimeSeconds.ToString(CultureInfo.InvariantCulture), Emphasis.Muted),
            ProductPresentation.Cell(view.Command ?? "—", Emphasis.Muted),
        }).ToArray();
        var view = new PresentationView(
        [
            new FieldsSection(
                fields.Select(field => PresentedField.Of(field.Label, field.Value)).ToArray())
            {
                Title = runningOnly ? "Running sessions" : "Session history",
            },
            new TableSection(
                ["State", "Game", "Profile", "Pid", "Started", "Seconds", "Command"], rows)
            {
                Title = runningOnly ? "Running" : "Sessions",
            },
        ]);
        return new RichProductResult(
            true, fields, view, new LibrarySessionList(views, runningOnly));
    }

    private async Task<ProductCommandResult> StopAsync(
        LibraryStopInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);

        var all = await sessions.ReconcileAsync(ct).ConfigureAwait(false);
        var running = all
            .Where(session => session.GameId.Equals(id, StringComparison.Ordinal))
            .Where(session => session.State is LocalSessionStates.Starting
                or LocalSessionStates.Running)
            .ToArray();
        LocalSession? selected = null;
        if (!string.IsNullOrWhiteSpace(input.Session))
        {
            selected = running.FirstOrDefault(session =>
                session.Id.Equals(input.Session.Trim(), StringComparison.Ordinal));
            if (selected is null)
            {
                return ProductCommandResult.Refusal(
                    LocalGameErrors.SessionNotFound,
                    $"No running supervised session '{input.Session}' for '{id}'.");
            }

            running = [selected];
        }

        if (running.Length == 0)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.SessionNotRunning,
                $"No supervised session is running for '{id}'. Run 'rl library running'.");
        }

        var target = selected ?? running[0];
        var stopCommand = StopCommand(id, target.Id);
        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "stop"),
                new("Game", game.Name),
                new("Sessions", running.Length.ToString(CultureInfo.InvariantCulture)),
                new("Session", target.Id),
                new("State", target.State),
                new("Consent", "Re-run with --yes to request cancellation through the daemon."),
                new("Next", stopCommand),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Session stop preview", previewFields),
                new LibrarySessionActionResult(
                    false, true, "stop", target.Id, id, target.State,
                    "Cancellation is not requested yet.", null, stopCommand));
        }

        if (daemon is null || !await daemon.IsRunningAsync(ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.DaemonUnavailable,
                "The daemon is not running, so a supervised session cannot be cancelled. "
                + "Start it with 'rl daemon start'.");
        }

        var failures = new List<string>();
        var canceled = 0;
        foreach (var session in running)
        {
            if (await daemon.CancelAsync(session.Id, ct).ConfigureAwait(false))
            {
                canceled++;
                continue;
            }

            var current = await sessions.GetAsync(session.Id, ct).ConfigureAwait(false);
            if (current is not null && !LibrarySessionProcess.IsAlive(current))
            {
                await sessions.FinishAsync(current with
                {
                    State = LocalSessionStates.Abandoned,
                    EndedAt = DateTimeOffset.UtcNow,
                    Error = "The process was already gone when stop was requested.",
                }, ct).ConfigureAwait(false);
                canceled++;
                continue;
            }

            failures.Add(session.Id);
        }

        var fields = new List<ResultField>
        {
            new("Action", "stop"),
            new("Game", game.Name),
            new("Requested", running.Length.ToString(CultureInfo.InvariantCulture)),
            new("Cancelled", canceled.ToString(CultureInfo.InvariantCulture)),
            new("Next", "rl library running"),
        };
        if (failures.Count > 0)
            fields.Add(new ResultField("Failed", string.Join(", ", failures)));
        var accepted = failures.Count == 0;
        var payload = new LibrarySessionActionResult(
            accepted, false, "stop", target.Id, id, target.State,
            accepted
                ? "Cancellation was requested through the daemon."
                : "Some sessions could not be cancelled.",
            accepted ? null : LocalGameErrors.SessionNotRunning,
            "rl library running");
        return new RichProductResult(
            accepted, fields,
            ProductPanel(accepted ? "Session stop requested" : "Session stop incomplete", fields),
            payload);
    }

    private async Task<ProductCommandResult> PlayAsync(
        LibraryPlayInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var profile = game.FindProfile(input.Profile);
        if (profile is null)
            return ProfileNotFound(input.Profile ?? "");

        if (input.Background && input.Untracked)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.Invalid, "--background and --untracked cannot be combined.");
        }

        var readiness = LibraryRunner.Inspect(profile);
        if (!readiness.Ready)
        {
            return ProductCommandResult.Refusal(
                LibraryPresentation.MissingCode(readiness),
                readiness.Summary + " Run '" + LibraryPresentation.StatusCommand(game, profile)
                + "' for the recipe.");
        }

        IReadOnlyList<string> extra;
        try
        {
            extra = LibraryText.Split(input.Arguments);
        }
        catch (ArgumentException exception)
        {
            return ProductCommandResult.Refusal(LocalGameErrors.Invalid, exception.Message);
        }

        var spec = LibraryRunner.Build(profile, extra);
        var status = LibraryPresentation.StatusOf(game, profile);
        if (!input.AllowLaunch)
        {
            var previewFields = new List<ResultField>
            {
                new("Action", "play"),
                new("Profile", profile.Id),
                new("Command", spec.Display),
                new("Mode", input.Untracked ? "untracked one-shot" : "supervised daemon"),
                new("Consent", "Re-run with --allow-launch to start the process."),
                new("Next", LibraryPresentation.PlayCommand(game, profile)),
            };
            return new RichProductResult(
                true, previewFields, ProductPanel("Local launch preview", previewFields),
                new LocalGameActionResult(
                    false, true, "play", game.Id, profile.Id, null, spec.Display, null, null,
                    null, LibraryPresentation.PlayCommand(game, profile), status,
                    Supervised: !input.Untracked));
        }

        if (input.Untracked)
            return await LaunchUntrackedAsync(game, profile, spec, status, ct)
                .ConfigureAwait(false);
        return await LaunchSupervisedAsync(game, profile, spec, extra, input.Background, ct)
            .ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> LaunchUntrackedAsync(
        LocalGame game,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        LocalGameStatus status,
        CancellationToken ct)
    {
        string? processId;
        try
        {
            using var process = Process.Start(LibraryRunner.StartInfo(spec));
            if (process is null)
            {
                return LaunchFailure(game.Id, profile, spec,
                    "The operating system did not start the process.");
            }

            processId = process.Id.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is
            System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException)
        {
            return LaunchFailure(game.Id, profile, spec, exception.Message);
        }

        var launched = DateTimeOffset.UtcNow;
        var warning = await SaveLaunchAsync(game.Id, launched, ct).ConfigureAwait(false);
        warning = warning is null
            ? "Untracked one-shot: exit code and playtime are not supervised."
            : warning + " Untracked one-shot: exit code and playtime are not supervised.";
        var launchedGame = game with
        {
            LastLaunchedAt = launched,
            LaunchCount = game.LaunchCount + 1,
        };
        var launchedStatus = LibraryPresentation.StatusOf(launchedGame, profile);
        var resultFields = new List<ResultField>
        {
            new("Action", "play"),
            new("Profile", profile.Id),
            new("Process id", processId),
            new("Command", spec.Display),
            new("Mode", "untracked one-shot (--untracked)"),
            new("Tracking", "exit code and playtime are not supervised."),
            new("Next", LibraryPresentation.StatusCommand(launchedGame, profile)),
        };
        resultFields.Add(new ResultField("Warning", warning));
        return new RichProductResult(
            true,
            resultFields,
            ProductPanel("Local game started (untracked)", resultFields),
            new LocalGameActionResult(
                true, false, "play", game.Id, profile.Id, processId, spec.Display, null, null,
                warning, LibraryPresentation.StatusCommand(launchedGame, profile), launchedStatus,
                Supervised: false));
    }

    private async Task<ProductCommandResult> LaunchSupervisedAsync(
        LocalGame game,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        IReadOnlyList<string> extra,
        bool background,
        CancellationToken ct)
    {
        if (daemon is null || !await daemon.IsRunningAsync(ct).ConfigureAwait(false))
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.DaemonUnavailable,
                "A supervised launch needs the background daemon. Start it with 'rl daemon start', "
                + "or pass --untracked for an explicit one-shot launch.");
        }

        var target = game.DefaultProfile?.Id.Equals(profile.Id, StringComparison.Ordinal) == true
            ? game.Id
            : game.Id + "@" + profile.Id;
        var request = new DaemonRequest(
            DaemonProtocol.Submit,
            Kind: "library.play",
            Target: target,
            Argv: extra);
        string? operationId = null;
        OperationStatus? terminal = null;
        try
        {
            await foreach (var frame in daemon.SendAsync(request, ct).ConfigureAwait(false))
            {
                if (frame.Type == DaemonFrame.Error)
                {
                    return ProductCommandResult.Failure(
                        frame.Message ?? "The daemon refused the supervised launch.");
                }

                if (frame.Type == DaemonFrame.Ack)
                {
                    operationId = frame.OperationId;
                    if (background || options.MachineReadable)
                        break;
                    continue;
                }

                if (frame.Progress is { } progress)
                {
                    terminal = progress.Status;
                    if (!background && !options.MachineReadable)
                        options.Progress?.Report(progress);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.SessionUntracked,
                "The daemon connection ended before the supervised session was confirmed: "
                + exception.Message);
        }

        if (operationId is null)
            return ProductCommandResult.Failure("The daemon did not acknowledge the launch.");

        var session = await sessions.GetAsync(operationId!, ct).ConfigureAwait(false);
        var refreshed = await repository.GetAsync(game.Id, ct).ConfigureAwait(false) ?? game;
        var refreshedProfile = refreshed.FindProfile(profile.Id) ?? profile;
        var refreshedStatus = LibraryPresentation.StatusOf(refreshed, refreshedProfile);
        var finished = session?.EndedAt is not null;
        var failed = terminal is OperationStatus.Failed or OperationStatus.Canceled
            || session?.State is LocalSessionStates.Failed or LocalSessionStates.Stopped;
        var next = finished
            ? LibraryPresentation.StatusCommand(refreshed, refreshedProfile)
            : $"rl attach {operationId}";
        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Profile", profile.Id),
            new("Operation", operationId!),
            new("Mode", background ? "supervised (background)" : "supervised"),
            new("Command", spec.Display),
        };
        if (session?.ProcessId is { } pid)
            fields.Add(new ResultField("Process id", pid.ToString(CultureInfo.InvariantCulture)));
        fields.Add(new ResultField(
            "State",
            session?.State ?? (background ? "submitted" : terminal?.ToString() ?? "submitted")));
        if (session?.ExitCode is { } exitCode)
            fields.Add(new ResultField("Exit code", exitCode.ToString(CultureInfo.InvariantCulture)));
        if (session?.PlaytimeSeconds is > 0)
            fields.Add(new ResultField("Playtime",
                LibraryPresentation.Playtime(session.PlaytimeSeconds)));
        if (failed && session?.Error is { } error)
            fields.Add(new ResultField("Error", error));
        fields.Add(new ResultField("Next", next));
        return new RichProductResult(
            !failed,
            fields,
            ProductPanel(failed ? "Supervised launch failed" : "Local game supervised", fields),
            new LocalGameActionResult(
                !failed, false, "play", game.Id, profile.Id,
                session?.ProcessId?.ToString(CultureInfo.InvariantCulture), spec.Display,
                failed ? LocalGameErrors.SessionUntracked : null,
                failed ? session?.Error : null, null, next, refreshedStatus,
                operationId, session?.ExitCode, true));
    }

    private async Task<ProductCommandResult> RemoveAsync(
        LibraryRemoveInput input,
        CancellationToken ct)
    {
        var id = input.Id.Trim();
        if (!input.Yes)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.RemoveConfirmation,
                $"Re-run with --yes to delete the local recipe '{id}'. Game files are untouched.");
        }

        if (!await repository.DeleteAsync(id, ct).ConfigureAwait(false))
            return NotFound(id);
        var fields = new List<ResultField>
        {
            new("Action", "remove"),
            new("Id", id),
            new("Files", "the game directory and its files were not touched."),
            new("Next", "rl library list"),
        };
        return new RichProductResult(
            true, fields, ProductPanel("Local recipe removed", fields),
            new LocalGameActionResult(
                true, false, "remove", id, null, null, null, null, null, null,
                "rl library list", null));
    }

    private static ProductCommandResult StatusResult(
        LocalGame game,
        LocalLaunchProfile? profile)
    {
        var status = LibraryPresentation.StatusOf(game, profile);
        return new FetchProductResult(
            true,
            LibraryPresentation.StatusFields(status),
            LibraryPresentation.StatusView(status),
            status);
    }

    private static ProductCommandResult LaunchFailure(
        string id,
        LocalLaunchProfile profile,
        LocalLaunchSpec spec,
        string error)
    {
        var fields = new List<ResultField>
        {
            new("Action", "play"),
            new("Profile", profile.Id),
            new("Command", spec.Display),
            new("Error code", LocalGameErrors.LaunchFailed),
            new("Error", error),
        };
        return new RichProductResult(
            false, fields, ProductPanel("Local launch refused", fields),
            new LocalGameActionResult(
                false, false, "play", id, profile.Id, null, spec.Display,
                LocalGameErrors.LaunchFailed, error, null, null, null));
    }

    private static ProductCommandResult NotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.NotFound,
            $"No local game has id '{id}'. Run 'rl library list'.");

    private static ProductCommandResult ProfileNotFound(string id) =>
        ProductCommandResult.Refusal(
            LocalGameErrors.ProfileNotFound,
            $"No launch profile has id '{id}'.");

    private static ProductCommandResult InvalidId() =>
        ProductCommandResult.Refusal(
            LocalGameErrors.IdInvalid,
            "Use an id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");

    private static ProductCommandResult InvalidProfileId() =>
        ProductCommandResult.Refusal(
            LocalGameErrors.ProfileInvalid,
            "Use a profile id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");

    private async Task<string?> SaveLaunchAsync(
        string id,
        DateTimeOffset launched,
        CancellationToken ct)
    {
        try
        {
            var updated = await repository.UpdateAsync(
                id,
                game => game with
                {
                    LastLaunchedAt = launched,
                    LaunchCount = game.LaunchCount + 1,
                },
                ct).ConfigureAwait(false);
            return updated is null
                ? "The recipe was removed while the game was starting; launch state was not saved."
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The game is already running; a bookkeeping failure is a warning, not a refusal.
            return $"Launch state was not saved: {exception.Message}";
        }
    }

    private static bool Matches(LocalGame game, LibraryListInput input)
    {
        if (input.Hidden)
        {
            if (!game.Hidden)
                return false;
        }
        else if (!input.IncludeHidden && game.Hidden)
        {
            return false;
        }

        if (input.Favorite && !game.Favorite)
            return false;
        var metadata = game.MetadataOrEmpty;
        if (input.Category is { Length: > 0 } category
            && !Contains(game.Categories, category))
            return false;
        if (input.Tag is { Length: > 0 } tag && !Contains(game.Tags, tag))
            return false;
        if (input.Genre is { Length: > 0 } genre && !Contains(metadata.Genres, genre))
            return false;
        if (input.Platform is { Length: > 0 } platform
            && !EqualsText(metadata.Platform, platform))
            return false;
        if (input.Runner is { Length: > 0 } runner
            && !EqualsText(
                LibraryPresentation.DisplayRunner(game.DefaultProfile?.Runner), runner))
            return false;
        if (input.RunnerKind is { Length: > 0 } kind)
        {
            var profile = game.DefaultProfile;
            if (profile is null || !EqualsText(LibraryRunner.Kind(profile), kind))
                return false;
        }
        if (input.Query is { Length: > 0 } query)
        {
            var haystack = string.Join(
                '\n',
                new[]
                {
                    game.Id, game.Name, game.SortName, metadata.Description,
                    metadata.Developer, metadata.Publisher, game.Notes,
                }.Concat(game.Categories ?? []).Concat(game.Tags ?? []));
            if (!haystack.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static IEnumerable<LocalGame> Sort(
        IEnumerable<LocalGame> games,
        string? sort,
        bool descending)
    {
        var key = string.IsNullOrWhiteSpace(sort) ? "name" : sort.Trim().ToLowerInvariant();
        IOrderedEnumerable<LocalGame> ordered = key switch
        {
            "name" => games
                .OrderBy(game => game.SortKey, StringComparer.OrdinalIgnoreCase)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "added" => games
                .OrderBy(game => game.AddedAt ?? DateTimeOffset.MinValue)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "last-played" => games
                .OrderBy(game => game.LastLaunchedAt ?? DateTimeOffset.MinValue)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "playtime" => games
                .OrderBy(game => game.PlaytimeSeconds)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            "year" => games
                .OrderBy(game => game.MetadataOrEmpty.Year ?? int.MinValue)
                .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase),
            _ => throw new ArgumentException(
                "Unknown sort. Use name, added, last-played, playtime or year."),
        };
        return descending ? ordered.Reverse() : ordered;
    }

    private async Task<(ManagedRunner? Runner, ProductCommandResult? Error)>
        ResolveManagedRunnerAsync(string? runnerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runnerId))
            return (null, null);
        var managed = await managedRunners.GetAsync(runnerId.Trim(), ct).ConfigureAwait(false);
        return managed is null
            ? (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound,
                $"No managed runner has id '{runnerId.Trim()}'. Run 'rl library runner list'."))
            : (managed, null);
    }

    private static bool TryProfile(
        string id,
        string name,
        string executable,
        string? runner,
        string? runnerArguments,
        string? workingDirectory,
        string? prefix,
        string? arguments,
        string? environment,
        string? runnerKind,
        string? wineArch,
        string? dllOverrides,
        string? wrappers,
        string? runnerId,
        bool isDefault,
        out LocalLaunchProfile profile,
        out string error)
    {
        profile = null!;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(executable))
        {
            error = "An executable is required.";
            return false;
        }

        var program = LibraryText.NormalizeProgram(executable);
        if (program.Length == 0)
        {
            error = "An executable is required.";
            return false;
        }

        var profileName = string.IsNullOrWhiteSpace(name) ? "Default" : name.Trim();
        if (profileName.Length == 0)
        {
            error = "A profile name is required.";
            return false;
        }

        var kind = LibraryRunnerKinds.Infer(runner, runnerKind);
        if (!LibraryRunnerKinds.IsKnown(kind))
        {
            error = "Runner kind must be native, wine, proton, emulator or custom.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(runner)
            && kind is LibraryRunnerKinds.Emulator or LibraryRunnerKinds.Custom)
        {
            error = "A runner is required for the emulator and custom kinds.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(wineArch))
        {
            if (!IsWineArch(wineArch))
            {
                error = "Wine architecture must be win64 or win32.";
                return false;
            }

            if (kind != LibraryRunnerKinds.Wine)
            {
                error = "Wine architecture only applies to a wine profile.";
                return false;
            }
        }

        IReadOnlyDictionary<string, string> assignments;
        IReadOnlyDictionary<string, string> overrides;
        try
        {
            assignments = LibraryText.EnvironmentAssignments(environment);
            overrides = LibraryText.EnvironmentAssignments(dllOverrides);
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }

        var wrapperList = LibraryText.List(wrappers);
        if (wrapperList.Any(string.IsNullOrWhiteSpace))
        {
            error = "Wrapper commands cannot be blank.";
            return false;
        }

        var effectiveArguments = Optional(runnerArguments);
        if (kind == LibraryRunnerKinds.Proton && effectiveArguments is null)
            effectiveArguments = "run";

        var normalizedRunner = NormalizeRunner(runner);
        if (string.IsNullOrWhiteSpace(runner)
            && kind is LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton)
        {
            normalizedRunner = kind == LibraryRunnerKinds.Wine ? "wine" : "proton";
        }

        profile = new LocalLaunchProfile(
            id,
            profileName,
            program,
            normalizedRunner,
            effectiveArguments,
            DirectoryPath(workingDirectory),
            DirectoryPath(prefix),
            Optional(arguments),
            assignments.Count == 0 ? null : assignments,
            isDefault,
            kind,
            kind == LibraryRunnerKinds.Wine ? Optional(wineArch) ?? "win64" : null,
            overrides.Count == 0 ? null : overrides,
            wrapperList.Count == 0 ? null : wrapperList,
            runnerId);
        return true;
    }

    private static bool TryYear(int? year, out string error)
    {
        error = string.Empty;
        if (year is null)
            return true;
        if (year is < 1 or > 9999)
        {
            error = "--year must be between 1 and 9999.";
            return false;
        }

        return true;
    }

    private static HashSet<string> ParseClear(string? value)
    {
        var clear = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return clear;
        foreach (var field in value.Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (field is not ("sort-name" or "year" or "developer" or "publisher"
                or "platform" or "genre" or "description" or "categories" or "tags"
                or "notes" or "logo" or "cover" or "banner" or "hero" or "icon"
                or "wine-arch" or "dll-override" or "wrapper" or "runner-id"
                or "runner-args" or "workdir" or "prefix" or "args" or "env"))
            {
                throw new ArgumentException(
                    $"Unknown clear field '{field}'. Use sort-name, year, developer, publisher, "
                    + "platform, genre, description, categories, tags, notes, logo, cover, banner, "
                    + "hero, icon, wine-arch, dll-override, wrapper, runner-id, runner-args, "
                    + "workdir, prefix, args or env.",
                    nameof(value));
            }

            clear.Add(field);
        }

        return clear;
    }

    private static HashSet<string> ParseProfileClear(string? value)
    {
        var clear = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return clear;
        foreach (var field in value.Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (field is not ("wine-arch" or "dll-override" or "wrapper" or "runner-id"
                or "runner-args" or "workdir" or "prefix" or "args" or "env"))
            {
                throw new ArgumentException(
                    $"Unknown profile clear field '{field}'. Use wine-arch, dll-override, wrapper, "
                    + "runner-id, runner-args, workdir, prefix, args or env.",
                    nameof(value));
            }

            clear.Add(field);
        }

        return clear;
    }

    private static bool Conflicts(LibrarySetInput input, HashSet<string> clear)
    {
        return clear.Contains("sort-name") && input.SortName is not null
            || clear.Contains("year") && input.Year is not null
            || clear.Contains("developer") && input.Developer is not null
            || clear.Contains("publisher") && input.Publisher is not null
            || clear.Contains("platform") && input.Platform is not null
            || clear.Contains("genre") && input.Genres is not null
            || clear.Contains("description") && input.Description is not null
            || clear.Contains("categories") && input.Categories is not null
            || clear.Contains("tags") && input.Tags is not null
            || clear.Contains("notes") && input.Notes is not null
            || clear.Contains("logo") && input.Logo is not null
            || clear.Contains("cover") && input.Cover is not null
            || clear.Contains("banner") && input.Banner is not null
            || clear.Contains("hero") && input.Hero is not null
            || clear.Contains("icon") && input.Icon is not null
            || clear.Contains("wine-arch") && input.WineArch is not null
            || clear.Contains("dll-override") && input.DllOverrides is not null
            || clear.Contains("wrapper") && input.Wrappers is not null
            || clear.Contains("runner-id") && input.RunnerId is not null
            || clear.Contains("runner-args") && input.RunnerArguments is not null
            || clear.Contains("workdir") && input.WorkingDirectory is not null
            || clear.Contains("prefix") && input.Prefix is not null
            || clear.Contains("args") && input.Arguments is not null
            || clear.Contains("env") && input.Environment is not null;
    }

    private static bool ProfileConflicts(
        LibraryProfileSetInput input,
        HashSet<string> clear)
    {
        return clear.Contains("wine-arch") && input.WineArch is not null
            || clear.Contains("dll-override") && input.DllOverrides is not null
            || clear.Contains("wrapper") && input.Wrappers is not null
            || clear.Contains("runner-id") && input.RunnerId is not null
            || clear.Contains("runner-args") && input.RunnerArguments is not null
            || clear.Contains("workdir") && input.WorkingDirectory is not null
            || clear.Contains("prefix") && input.Prefix is not null
            || clear.Contains("args") && input.Arguments is not null
            || clear.Contains("env") && input.Environment is not null;
    }

    private async Task<ProductCommandResult> ArtworkCacheAsync(
        LibraryArtworkCacheInput input,
        CancellationToken ct)
    {
        IReadOnlyList<LocalGame> games;
        if (!string.IsNullOrWhiteSpace(input.Id))
        {
            var game = await repository.GetAsync(input.Id.Trim(), ct).ConfigureAwait(false);
            if (game is null)
                return NotFound(input.Id.Trim());
            games = [game];
        }
        else
        {
            games = await repository.ListAsync(ct).ConfigureAwait(false);
        }

        var entries = new List<LibraryArtworkEntry>();
        var cached = 0;
        var skipped = 0;
        foreach (var game in games)
        {
            if (input.Yes)
            {
                var (updated, cacheEntries) = artworkCache.Cache(game);
                entries.AddRange(cacheEntries);
                cached += cacheEntries.Count(entry => entry.Status is "cached" or "reused");
                skipped += cacheEntries.Count(entry => entry.Status == "missing");
                if (cacheEntries.Any(entry => entry.Status is "cached" or "reused"))
                    await repository.SaveAsync(updated, ct).ConfigureAwait(false);
            }
            else
            {
                var preview = artworkCache.Preview(game);
                entries.AddRange(preview);
                cached += preview.Count(entry => entry.Status == "ready");
                skipped += preview.Count(entry => entry.Status == "missing");
            }
        }

        var rows = entries
            .Select(entry => new[]
            {
                ProductPresentation.Cell(entry.Id, Emphasis.Muted),
                ProductPresentation.Cell(entry.Role),
                ProductPresentation.Cell(
                    entry.Status,
                    entry.Status is "missing" or "failed"
                        ? Emphasis.Warning
                        : entry.Status is "cached" or "ready"
                            ? Emphasis.Positive
                            : Emphasis.Muted),
                ProductPresentation.Cell(entry.CachedPath ?? entry.Source ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var fields = new List<ResultField>
        {
            new("Action", input.Yes ? "cache" : "preview"),
            new("Games", games.Count.ToString(CultureInfo.InvariantCulture)),
            new("Roles", entries.Count.ToString(CultureInfo.InvariantCulture)),
            new(input.Yes ? "Cached" : "Ready", cached.ToString(CultureInfo.InvariantCulture)),
            new("Skipped", skipped.ToString(CultureInfo.InvariantCulture)),
        };
        if (!input.Yes)
        {
            fields.Add(new ResultField(
                "Consent", "Re-run with --yes to copy these images into the managed cache."));
            fields.Add(new ResultField("Next", "rl library artwork cache --yes"));
        }
        else
        {
            fields.Add(new ResultField("Next", "rl library list"));
        }

        var detail = entries.Count == 0
            ? "No local artwork is configured on these games."
            : null;
        if (detail is not null)
            fields.Add(new ResultField("Detail", detail));
        var result = new LibraryArtworkResult(
            input.Yes ? "cache" : "preview",
            !input.Yes,
            games.Count,
            cached,
            skipped,
            entries,
            detail);
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = input.Yes ? "Artwork cached" : "Artwork preview",
                },
                new TableSection(["Game", "Role", "Status", "Path"], rows)
                {
                    Title = "Artwork roles",
                },
            ]),
            result);
    }

    private async Task<ProductCommandResult> MetadataFetchAsync(
        LibraryMetadataFetchInput input,
        CancellationToken ct)
    {
        var provider = input.Provider.Trim().ToLowerInvariant();
        if (provider != "steam")
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.MetadataProviderInvalid,
                "The only online metadata provider is 'steam'.");
        }

        var id = input.Id.Trim();
        var game = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (game is null)
            return NotFound(id);
        var metadata = game.MetadataOrEmpty;
        if (metadata.Source != SteamAppImport.Source)
        {
            return ProductCommandResult.Refusal(
                LocalGameErrors.MetadataUnavailable,
                "Online metadata needs a game imported from --from steam-apps.");
        }

        if (!input.Yes)
        {
            var previewFields = new List<ResultField>
            {
                new("Provider", provider),
                new("Source", metadata.Source),
                new("SourceId", metadata.SourceId ?? "—"),
                new("Consent", "Re-run with --yes to fetch metadata and artwork from Steam."),
                new("Next", $"rl library metadata fetch {LibraryText.Quote(id)} --yes"),
            };
            return new RichProductResult(
                true,
                previewFields,
                new PresentationView(
                [
                    new FieldsSection(
                        previewFields.Select(field => PresentedField.Of(field.Label, field.Value))
                            .ToArray())
                    {
                        Title = "Metadata preview",
                    },
                ]),
                new LibraryMetadataResult(
                    id, provider, true, false, [], [], "Nothing was fetched."));
        }

        OnlineMetadataPatch patch;
        try
        {
            patch = await LibraryOnlineMetadata.FetchAsync(game, provider, ct).ConfigureAwait(false);
        }
        catch (LibraryMetadataException exception)
        {
            return ProductCommandResult.Refusal(exception.Code, exception.Message);
        }

        var artworkEntries = new List<LibraryArtworkEntry>();
        foreach (var (role, url) in patch.ArtworkUrls)
        {
            try
            {
                var path = await artworkCache.DownloadAsync(game.Id, role, url, ct)
                    .ConfigureAwait(false);
                artworkEntries.Add(new LibraryArtworkEntry(
                    id, role, url, path, "cached", null));
            }
            catch (LibraryArtworkException exception)
            {
                artworkEntries.Add(new LibraryArtworkEntry(
                    id, role, url, null, "failed", exception.Message));
            }
        }

        var saved = await repository.UpdateAsync(
            id,
            current =>
            {
                var currentMetadata = current.MetadataOrEmpty;
                var currentArtwork = current.ArtworkOrEmpty;
                foreach (var entry in artworkEntries.Where(entry => entry.Status == "cached"))
                {
                    if (entry.CachedPath is not null)
                        currentArtwork = LibraryArtworkCache.WithRole(
                            currentArtwork, entry.Role, entry.CachedPath);
                }

                return current with
                {
                    Metadata = currentMetadata with
                    {
                        Year = patch.Metadata.Year ?? currentMetadata.Year,
                        Developer = patch.Metadata.Developer ?? currentMetadata.Developer,
                        Publisher = patch.Metadata.Publisher ?? currentMetadata.Publisher,
                        Platform = patch.Metadata.Platform ?? currentMetadata.Platform,
                        Description = patch.Metadata.Description ?? currentMetadata.Description,
                        Genres = patch.Metadata.Genres ?? currentMetadata.Genres,
                    },
                    Artwork = currentArtwork,
                };
            },
            ct).ConfigureAwait(false);
        if (saved is null)
            return NotFound(id);
        var result = new LibraryMetadataResult(
            id,
            provider,
            false,
            true,
            patch.Fields,
            artworkEntries,
            patch.Fields.Count == 0 && artworkEntries.Count == 0
                ? "Steam returned no additional metadata."
                : null);
        var rows = artworkEntries
            .Select(entry => new[]
            {
                ProductPresentation.Cell(entry.Role),
                ProductPresentation.Cell(
                    entry.Status,
                    entry.Status == "cached" ? Emphasis.Positive : Emphasis.Warning),
                ProductPresentation.Cell(entry.CachedPath ?? entry.Source ?? "—", Emphasis.Muted),
            })
            .ToArray();
        var fields = new List<ResultField>
        {
            new("Provider", provider),
            new("Updated", "yes"),
            new("Fields", string.Join(", ", patch.Fields)),
            new("Artwork", artworkEntries.Count(entry => entry.Status == "cached")
                .ToString(CultureInfo.InvariantCulture)),
            new("Next", $"rl library status {LibraryText.Quote(id)}"),
        };
        if (result.Detail is not null)
            fields.Add(new ResultField("Detail", result.Detail));
        return new RichProductResult(
            true,
            fields,
            new PresentationView(
            [
                new FieldsSection(
                    fields.Select(field => PresentedField.Of(field.Label, field.Value))
                        .ToArray())
                {
                    Title = "Steam metadata",
                },
                new TableSection(["Role", "Status", "Path"], rows)
                {
                    Title = "Artwork",
                },
            ]),
            result);
    }

    private static IReadOnlyList<LibraryImportCandidate> ReadRookExport(string file)
    {
        var path = Path.GetFullPath(LibraryText.ExpandPath(file));
        if (!File.Exists(path))
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                $"Rook library export not found at {path}.");
        }

        try
        {
            var document = JsonSerializer.Deserialize<LibraryExport>(
                File.ReadAllText(path), ExportJson);
            if (document is null || document.SchemaVersion != ExportSchemaVersion)
            {
                throw new LibraryImportException(
                    LocalGameErrors.ExportInvalid,
                    $"'{path}' is not a schema-{ExportSchemaVersion} Rook library export.");
            }

            return document.Games
                .Select(game => new LibraryImportCandidate(game, "Rook library export"))
                .ToArray();
        }
        catch (LibraryImportException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or JsonException)
        {
            throw new LibraryImportException(
                LocalGameErrors.ExportInvalid,
                $"Could not read '{path}': {exception.Message}");
        }
    }

    private static bool IsImportable(LocalGame game) =>
        IsValidId(game.Id)
        && !string.IsNullOrWhiteSpace(game.Name)
        && game.DefaultProfile is { } profile
        && IsValidId(profile.Id)
        && !string.IsNullOrWhiteSpace(profile.Executable);

    private static string ImportDetail(LocalGame game, string? detail)
    {
        var profile = game.DefaultProfile;
        var command = profile is null ? null : LibraryRunner.Build(profile, []).Display;
        return command is null
            ? detail ?? "—"
            : $"{detail ?? "—"}; command: {command}";
    }

    private static bool IsWineArch(string? value) =>
        value is "win32" or "win64";

    private static IReadOnlyDictionary<string, string>? OverridesOrNull(string? value)
    {
        var overrides = LibraryText.EnvironmentAssignments(value);
        return overrides.Count == 0 ? null : overrides;
    }

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }

    private static string NormalizeRunner(string? runner) =>
        string.IsNullOrWhiteSpace(runner)
            || runner.Trim().Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
                ? LibraryRunner.Native
                : LibraryText.NormalizeProgram(runner.Trim());

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Text(string? value, string? fallback) =>
        value is null ? fallback : Optional(value);

    private static string? PathText(string? value, string? fallback) =>
        value is null ? fallback : PathOrNull(value);

    private static string? PathOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.GetFullPath(LibraryText.ExpandPath(value));

    private static string? DirectoryPath(string? value) => PathOrNull(value);

    private static IReadOnlyList<string>? ListOrNull(string? value)
    {
        var values = LibraryText.List(value);
        return values.Count == 0 ? null : values;
    }

    private static bool Contains(IReadOnlyList<string>? values, string needle) =>
        values is not null
        && values.Any(value => value.Equals(needle.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool EqualsText(string? value, string needle) =>
        string.Equals(value?.Trim(), needle.Trim(), StringComparison.OrdinalIgnoreCase);

    private static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);
}
