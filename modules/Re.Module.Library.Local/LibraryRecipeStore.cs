using System.Runtime.CompilerServices;
using Re.Abi;
using Re.Product;

namespace Re.Module.Library.Local;

/// <summary>The one durable owner of local-game entries and the implementation of
/// <see cref="ILibraryRecipeAuthority"/>. The store is the same SQLite component database the rest
/// of the launcher uses, so removing the module does not delete a person's library and adding it
/// back finds the same entries. Every repository instance over the same store shares one write
/// gate, so local commands and optional providers cannot interleave an add with a rewrite on a
/// store that lacks an atomic transaction. The raw store type stays internal: other modules receive
/// only the authority interface, which keeps recipe validation and merge rules in this module.</summary>
internal sealed class LibraryRecipeStore(IStore store) : ILibraryRecipeAuthority
{
    public const string Kind = "library.game";

    private static readonly ConditionalWeakTable<IStore, SemaphoreSlim> Gates = new();

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _writeGate =
        Gates.GetValue(store, _ => new SemaphoreSlim(1, 1));

    public async Task<IReadOnlyList<LocalGame>> ListAsync(CancellationToken ct = default)
    {
        var games = new List<LocalGame>();
        await foreach (var (entity, game) in store.QueryAsync<LocalGame>(ct).ConfigureAwait(false))
        {
            if (entity.Kind == Kind)
                games.Add(game);
        }

        return games
            .OrderBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(game => game.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<LocalGame?> GetAsync(string id, CancellationToken ct = default) =>
        store.GetAsync<LocalGame>(Entity(id), ct);

    public async Task<LibraryAddResult> AddAsync(LocalGame game, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (Validate(game) is { } refusal)
            return refusal;

        var normalized = Normalize(game);
        if (!await TryAddAsync(normalized, ct).ConfigureAwait(false))
        {
            return LibraryAddResult.Refused(
                LocalGameErrors.Duplicate,
                $"A local game with id '{normalized.Id}' already exists. Remove it before adding another.");
        }

        return LibraryAddResult.Success(normalized);
    }

    /// <summary>Adds only when the id is still free. An atomic store does the check and insert in
    /// one transaction; a store without that capability falls back to this repository's gate.</summary>
    private async Task<bool> TryAddAsync(LocalGame game, CancellationToken ct)
    {
        if (_atomic is not null)
            return (await _atomic.TryAddAsync(Entity(game.Id), game, ct).ConfigureAwait(false)).Written;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await store.GetAsync<LocalGame>(Entity(game.Id), ct).ConfigureAwait(false)
                is not null)
                return false;
            await store.SetAsync(Entity(game.Id), game, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Reads and updates one record atomically. Returns null when the entry was removed
    /// before the update or when the store's address holds a different type.</summary>
    internal async Task<LocalGame?> UpdateAsync(
        string id,
        Func<LocalGame, LocalGame> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_atomic is not null)
        {
            LocalGame? next = null;
            var result = await _atomic.UpdateAsync<LocalGame>(
                Entity(id),
                current => next = update(current),
                ct).ConfigureAwait(false);
            return result.Written ? next : null;
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await store.GetAsync<LocalGame>(Entity(id), ct).ConfigureAwait(false);
            if (current is null)
                return null;
            var next = update(current);
            await store.SetAsync(Entity(id), next, ct).ConfigureAwait(false);
            return next;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<LocalGame?> UpdateMetadataAsync(
        string id,
        LibraryMetadataPatch patch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        return await UpdateAsync(
            id,
            current =>
            {
                var metadata = current.MetadataOrEmpty;
                var artwork = current.ArtworkOrEmpty;
                var nextMetadata = metadata with
                {
                    Year = metadata.Year ?? patch.Year,
                    Developer = Fill(metadata.Developer, patch.Developer),
                    Publisher = Fill(metadata.Publisher, patch.Publisher),
                    Platform = Fill(metadata.Platform, patch.Platform),
                    Description = Fill(metadata.Description, patch.Description),
                    Genres = metadata.Genres is { Count: > 0 }
                        ? metadata.Genres
                        : patch.Genres,
                };
                var nextArtwork = patch.Artwork is null
                    ? artwork
                    : artwork with
                    {
                        Logo = FillArtwork(artwork.Logo, patch.Artwork.Logo),
                        Cover = FillArtwork(artwork.Cover, patch.Artwork.Cover),
                        Banner = FillArtwork(artwork.Banner, patch.Artwork.Banner),
                        Hero = FillArtwork(artwork.Hero, patch.Artwork.Hero),
                        Icon = FillArtwork(artwork.Icon, patch.Artwork.Icon),
                    };
                return current with
                {
                    Metadata = HasMetadata(nextMetadata) ? nextMetadata : current.Metadata,
                    Artwork = HasArtwork(nextArtwork) ? nextArtwork : current.Artwork,
                };
            },
            ct).ConfigureAwait(false);
    }

    public async Task<LocalGame?> UpdateArtworkAsync(
        string id,
        LibraryArtworkPatch artwork,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(artwork);
        return await UpdateAsync(
            id,
            current =>
            {
                var currentArtwork = current.ArtworkOrEmpty;
                var next = currentArtwork with
                {
                    Logo = artwork.Logo ?? currentArtwork.Logo,
                    Cover = artwork.Cover ?? currentArtwork.Cover,
                    Banner = artwork.Banner ?? currentArtwork.Banner,
                    Hero = artwork.Hero ?? currentArtwork.Hero,
                    Icon = artwork.Icon ?? currentArtwork.Icon,
                };
                return current with
                {
                    Artwork = HasArtwork(next) ? next : current.Artwork,
                };
            },
            ct).ConfigureAwait(false);
    }

    public async Task<LocalGame?> UpdateProfileOverridesAsync(
        string id,
        string profileId,
        Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> update,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(update);

        var current = await GetAsync(id, ct).ConfigureAwait(false);
        if (current?.FindProfile(profileId) is null)
            return null;

        var updated = await UpdateAsync(
            id,
            game =>
            {
                var profile = game.FindProfile(profileId);
                if (profile is null)
                    return game;
                var next = update(profile.DllOverridesOrEmpty);
                if (!IsValidEnvironment(next))
                {
                    throw new ArgumentException(
                        "DLL overrides must use non-empty keys without '=' or NUL characters.",
                        nameof(update));
                }

                var replacement = profile with
                {
                    DllOverrides = next.Count == 0
                        ? null
                        : new Dictionary<string, string>(next, StringComparer.Ordinal),
                };
                return game with
                {
                    Profiles = game.ProfileList
                        .Select(item => item.Id.Equals(profile.Id, StringComparison.Ordinal)
                            ? replacement
                            : item)
                        .ToArray(),
                };
            },
            ct).ConfigureAwait(false);
        return updated?.FindProfile(profileId) is null ? null : updated;
    }

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        WriteAsync(() => store.DeleteAsync<LocalGame>(Entity(id), ct), ct);

    private static LibraryAddResult? Validate(LocalGame game)
    {
        if (!LibraryText.IsValidId(game.Id))
        {
            return LibraryAddResult.Refused(
                LocalGameErrors.IdInvalid,
                "Use an id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");
        }

        if (string.IsNullOrWhiteSpace(game.Name))
        {
            return LibraryAddResult.Refused(
                LocalGameErrors.Invalid, "A display name is required.");
        }

        var profiles = game.ProfileList;
        if (profiles.Count == 0)
        {
            return LibraryAddResult.Refused(
                LocalGameErrors.ProfileInvalid, "At least one launch profile is required.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (!LibraryText.IsValidId(profile.Id))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.ProfileInvalid,
                    "Use a profile id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");
            }

            if (!ids.Add(profile.Id))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.ProfileDuplicate,
                    $"Profile id '{profile.Id}' appears twice.");
            }

            if (string.IsNullOrWhiteSpace(profile.Executable))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.ExecutableMissing,
                    $"Profile '{profile.Id}' has no executable.");
            }

            var kind = LibraryRunnerKinds.Infer(profile.Runner, profile.RunnerKind);
            if (!LibraryRunnerKinds.IsKnown(kind))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.Invalid,
                    "Runner kind must be native, wine, proton, emulator or custom.");
            }

            if (!LibraryRunnerKinds.IsSupportedOnCurrentHost(kind))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.ProfileInvalid,
                    LibraryRunnerKinds.UnsupportedMessage(kind));
            }

            if (string.IsNullOrWhiteSpace(profile.Runner)
                && kind is LibraryRunnerKinds.Emulator or LibraryRunnerKinds.Custom)
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.RunnerMissing,
                    "A runner is required for the emulator and custom kinds.");
            }

            if (!string.IsNullOrWhiteSpace(profile.WineArch)
                && kind != LibraryRunnerKinds.Wine)
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.Invalid, "Wine architecture only applies to a wine profile.");
            }

            if (!IsValidEnvironment(profile.EnvironmentOrEmpty)
                || !IsValidEnvironment(profile.DllOverridesOrEmpty))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.Invalid,
                    "Environment and DLL override keys must be non-empty and contain no '=' or NUL; "
                    + "values cannot contain NUL.");
            }

            if (profile.WrappersOrEmpty.Any(string.IsNullOrWhiteSpace))
            {
                return LibraryAddResult.Refused(
                    LocalGameErrors.Invalid, "Wrapper commands cannot be blank.");
            }
        }

        return null;
    }

    private static LocalGame Normalize(LocalGame game)
    {
        var profiles = game.ProfileList.Select(profile =>
        {
            var kind = LibraryRunnerKinds.Infer(profile.Runner, profile.RunnerKind);
            var runner = profile.Runner;
            if (string.IsNullOrWhiteSpace(runner)
                && kind is LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton)
            {
                runner = kind == LibraryRunnerKinds.Wine ? "wine" : "proton";
            }

            return profile with
            {
                Runner = runner,
                RunnerKind = kind,
                WineArch = kind == LibraryRunnerKinds.Wine
                    ? string.IsNullOrWhiteSpace(profile.WineArch) ? "win64" : profile.WineArch
                    : null,
            };
        }).ToArray();

        if (profiles.All(profile => !profile.IsDefault))
            profiles[0] = profiles[0] with { IsDefault = true };
        var defaultSeen = false;
        for (var index = 0; index < profiles.Length; index++)
        {
            if (!profiles[index].IsDefault)
                continue;
            if (defaultSeen)
                profiles[index] = profiles[index] with { IsDefault = false };
            else
                defaultSeen = true;
        }

        return game with
        {
            Name = game.Name.Trim(),
            Profiles = profiles,
            AddedAt = game.AddedAt ?? DateTimeOffset.UtcNow,
            SchemaVersion = 2,
        };
    }

    private static string? Fill(string? current, string? incoming) =>
        string.IsNullOrWhiteSpace(current)
            ? string.IsNullOrWhiteSpace(incoming) ? null : incoming.Trim()
            : current;

    private static string? FillArtwork(string? current, string? incoming) =>
        string.IsNullOrWhiteSpace(current) ? incoming : current;

    private static bool HasMetadata(LocalGameMetadata metadata) =>
        metadata.Year is not null
        || metadata.Developer is not null
        || metadata.Publisher is not null
        || metadata.Platform is not null
        || metadata.Description is not null
        || metadata.Genres is { Count: > 0 }
        || metadata.Source is not null
        || metadata.SourceId is not null;

    private static bool HasArtwork(LocalGameArtwork artwork) =>
        artwork.Primary is not null;

    private static bool IsValidEnvironment(IReadOnlyDictionary<string, string> values) =>
        values.All(pair =>
            !string.IsNullOrWhiteSpace(pair.Key)
            && !pair.Key.Contains('=', StringComparison.Ordinal)
            && !pair.Key.Contains('\0', StringComparison.Ordinal)
            && !pair.Value.Contains('\0', StringComparison.Ordinal));

    private async Task WriteAsync(Func<Task> write, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await write().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<T> WriteAsync<T>(Func<Task<T>> write, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await write().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static EntityRef Entity(string id) => new(Kind, id);
}
