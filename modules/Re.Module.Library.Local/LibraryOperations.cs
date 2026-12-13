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
/// recipes, writes user presentation adjustments to the shared library overlay and manages runtime
/// and prefix components separately. Game files are never owned or modified except for the
/// reversible prefix DLL copy.</summary>
internal sealed partial class LibraryOperations(
    LibraryRecipeStore repository,
    LibraryOverlayRepository overlay,
    ExtensionPointSlot<ICompatibilityRuntime>? compatibility,
    IPlayStats? playStats)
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
                ("library.export", LibraryExportInput value) => await ExportAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.remove", LibraryRemoveInput value) => await RemoveAsync(value, ct)
                    .ConfigureAwait(false),
                ("library.scan", LibraryScanInput value) => await ScanAsync(value, ct)
                    .ConfigureAwait(false),
                _ => ProductCommandResult.Failure(
                    $"Local library operation '{operation}' is not available in this build."),
            };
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
            Profiles: [profile],
            Metadata: metadata,
            Artwork: artwork,
            AddedAt: DateTimeOffset.UtcNow);
        var added = await repository.AddAsync(game, ct).ConfigureAwait(false);
        if (!added.Added)
        {
            return ProductCommandResult.Refusal(
                added.Code ?? LocalGameErrors.Duplicate,
                added.Message ?? $"A local game with id '{id}' already exists.");
        }

        await UpdateOverlayAsync(id, input, ct).ConfigureAwait(false);
        return await StatusResultAsync(added.Game!, added.Game!.DefaultProfile, null, ct)
            .ConfigureAwait(false);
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
        if (input.Runner is not null || input.RunnerKind is not null)
        {
            var current = game.DefaultProfile!;
            var nextKind = managedRunner?.Kind
                ?? (input.RunnerKind is null
                    ? input.Runner is null
                        ? current.RunnerKind
                        : LibraryRunnerKinds.Infer(input.Runner, null)
                    : LibraryRunnerKinds.Normalize(input.RunnerKind));
            if (!LibraryRunnerKinds.IsSupportedOnCurrentHost(nextKind))
            {
                return ProductCommandResult.Refusal(
                    LocalGameErrors.ProfileInvalid,
                    LibraryRunnerKinds.UnsupportedMessage(nextKind));
            }
        }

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
        await UpdateOverlayAsync(id, input, clear, ct).ConfigureAwait(false);
        return await StatusResultAsync(updated, updated.DefaultProfile, null, ct)
            .ConfigureAwait(false);
    }

    private static LocalGame ApplySet(
        LocalGame game,
        LibrarySetInput input,
        HashSet<string> clear,
        string name,
        CompatibilityRunner? managedRunner)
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
            Metadata = nextMetadata,
            Artwork = nextArtwork,
            Profiles = profiles,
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
        return await StatusResultAsync(updated, profile, null, ct).ConfigureAwait(false);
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
        if (input.Runner is not null || input.RunnerKind is not null)
        {
            var current = game.FindProfile(profileId)!;
            var nextKind = managedRunner?.Kind
                ?? (input.RunnerKind is null
                    ? input.Runner is null
                        ? current.RunnerKind
                        : LibraryRunnerKinds.Infer(input.Runner, null)
                    : LibraryRunnerKinds.Normalize(input.RunnerKind));
            if (!LibraryRunnerKinds.IsSupportedOnCurrentHost(nextKind))
            {
                return ProductCommandResult.Refusal(
                    LocalGameErrors.ProfileInvalid,
                    LibraryRunnerKinds.UnsupportedMessage(nextKind));
            }
        }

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
        return await StatusResultAsync(updated, updated.FindProfile(profileId), null, ct)
            .ConfigureAwait(false);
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
        return await StatusResultAsync(updated, updated.DefaultProfile, null, ct)
            .ConfigureAwait(false);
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
        return await StatusResultAsync(updated, updated.FindProfile(profileId), null, ct)
            .ConfigureAwait(false);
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
        await overlay.DeleteAsync(OverlayId(id), ct).ConfigureAwait(false);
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

    private async Task<ProductCommandResult> StatusResultAsync(
        LocalGame game,
        LocalLaunchProfile? profile,
        GameStats? stats,
        CancellationToken ct)
    {
        var user = await overlay.GetAsync(OverlayId(game.Id), ct).ConfigureAwait(false);
        var status = LibraryPresentation.StatusOf(game, profile, stats, user);
        return new FetchProductResult(
            true,
            LibraryPresentation.StatusFields(status),
            LibraryPresentation.StatusView(status),
            status);
    }

    private async Task UpdateOverlayAsync(
        string id,
        LibraryAddInput input,
        CancellationToken ct)
    {
        var patch = new LibraryOverlayPatch(
            Favorite: input.Favorite,
            Hidden: input.Hidden,
            SortName: input.SortName,
            Categories: input.Categories,
            Tags: input.Tags,
            Notes: input.Notes);
        if (!patch.HasChanges)
            return;

        var entryId = OverlayId(id);
        await overlay.UpdateAsync(
            entryId,
            current => LibraryOverlayMerge.Apply(
                current,
                entryId,
                patch,
                LibraryOverlayArtworkOwner.Recipe),
            ct).ConfigureAwait(false);
    }

    private async Task UpdateOverlayAsync(
        string id,
        LibrarySetInput input,
        HashSet<string> clear,
        CancellationToken ct)
    {
        var patch = new LibraryOverlayPatch(
            Favorite: input.Favorite,
            NoFavorite: input.NoFavorite,
            Hidden: input.Hidden,
            NoHidden: input.NoHidden,
            SortName: input.SortName,
            ClearSortName: clear.Contains("sort-name"),
            Categories: input.Categories,
            ClearCategories: clear.Contains("categories"),
            Tags: input.Tags,
            ClearTags: clear.Contains("tags"),
            Notes: input.Notes,
            ClearNotes: clear.Contains("notes"),
            Logo: input.Logo,
            ClearLogo: clear.Contains("logo"),
            Cover: input.Cover,
            ClearCover: clear.Contains("cover"),
            Banner: input.Banner,
            ClearBanner: clear.Contains("banner"),
            Hero: input.Hero,
            ClearHero: clear.Contains("hero"),
            Icon: input.Icon,
            ClearIcon: clear.Contains("icon"));
        if (!patch.HasChanges)
            return;

        var entryId = OverlayId(id);
        await overlay.UpdateAsync(
            entryId,
            current => LibraryOverlayMerge.Apply(
                current,
                entryId,
                patch,
                LibraryOverlayArtworkOwner.Recipe),
            ct).ConfigureAwait(false);
    }

    private static string OverlayId(string gameId) => LibraryGameStatus.IdPrefix + gameId;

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

    private async Task<(CompatibilityRunner? Runner, ProductCommandResult? Error)>
        ResolveManagedRunnerAsync(string? runnerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runnerId))
            return (null, null);
        if (compatibility is null)
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound,
                "The optional proton module is not installed; "
                + "install it or name a system runner with --runner."));
        }

        var status = compatibility.Status;
        if (status != ExtensionPointStatus.Ready)
        {
            var (code, message) = status switch
            {
                ExtensionPointStatus.Conflicted =>
                    (ManagedRunnerErrors.ProviderConflict,
                        "Several compatibility providers compete for the managed-runner slot; "
                        + "no runner can be selected. Remove one provider and retry."),
                ExtensionPointStatus.DeniedByTrust =>
                    (ManagedRunnerErrors.ProviderDenied,
                        "The compatibility provider is below the managed-runner point's trust "
                        + "minimum; no runner can be selected."),
                ExtensionPointStatus.Misconfigured =>
                    (ManagedRunnerErrors.ProviderMisconfigured,
                        "The compatibility provider is misconfigured; no runner can be selected."),
                _ => (ManagedRunnerErrors.ProviderFailed,
                    "The compatibility point is unavailable; no runner can be selected."),
            };
            return (null, ProductCommandResult.Refusal(code, message));
        }

        if (!compatibility.TryGetSingle(out Contribution<ICompatibilityRuntime>? contribution))
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.NotFound,
                "The optional proton module is not installed; "
                + "install it or name a system runner with --runner."));
        }

        CompatibilityRunner? managed;
        try
        {
            managed = await contribution.Value.FindRunnerAsync(runnerId.Trim(), ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, ProductCommandResult.Refusal(
                ManagedRunnerErrors.ProviderFailed,
                "The compatibility provider failed while resolving a managed runner: "
                + exception.Message));
        }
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

        if (!LibraryRunnerKinds.IsSupportedOnCurrentHost(kind))
        {
            error = LibraryRunnerKinds.UnsupportedMessage(kind);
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
        return await StatusResultAsync(game, selected, stats, ct).ConfigureAwait(false);
    }
}
