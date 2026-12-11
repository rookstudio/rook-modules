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

namespace Re.Module.Library.Local;

/// <summary>Local-recipe use cases exposed under the shared <c>rl library</c> group.</summary>
public interface ILocalLibraryOperations : IProductOperations;

/// <summary>Executes the local library use cases. Every write is explicit; the module stores
/// recipes and presentation metadata, plus separately managed runtime and prefix components.
/// Game files are never owned or modified except for the reversible prefix DLL copy.</summary>
internal sealed partial class LibraryOperations(
    LibraryRepository repository,
    ManagedRunnerRepository managedRunners,
    ManagedComponentRepository managedComponents,
    LibraryInstaller installer,
    ModuleOptions options,
    LibraryArtworkCache artworkCache,
    IPlayStats? playStats,
    HttpClient? http = null)
    : ILocalLibraryOperations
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
        LocalLaunchProfile? profile,
        GameStats? stats = null)
    {
        var status = LibraryPresentation.StatusOf(game, profile, stats);
        return new FetchProductResult(
            true,
            LibraryPresentation.StatusFields(status),
            LibraryPresentation.StatusView(status),
            status);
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
        var stats = playStats is null
            ? null
            : await playStats.GetGameAsync(
                LibraryGameStatus.IdPrefix + id, ct).ConfigureAwait(false);
        return StatusResult(game, selected, stats);
    }
}
