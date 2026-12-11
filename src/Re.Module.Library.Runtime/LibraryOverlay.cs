using System.Runtime.CompilerServices;
using Re.Abi;

namespace Re.Module.Library.Runtime;

/// <summary>One user-owned adjustment to any game entry, keyed by the platform's stable
/// <c>GameStatus.Id</c>. A null member means the entry has no overlay opinion and the catalog
/// falls back to the contribution's facts. The record is deliberately library-owned: a game module
/// never reads or writes it, and removing the library module leaves the contribution untouched.</summary>
public sealed record LibraryOverlayEntry(
    string EntryId,
    bool? Favorite = null,
    bool? Hidden = null,
    string? SortName = null,
    IReadOnlyList<string>? Categories = null,
    IReadOnlyList<string>? Tags = null,
    string? Notes = null,
    LibraryOverlayArtwork? Artwork = null,
    DateTimeOffset? UpdatedAt = null);

/// <summary>Custom artwork paths in the overlay. Local image roles are presentation only; a
/// missing file falls back to the contribution's own image or to letters.</summary>
public sealed record LibraryOverlayArtwork(
    string? Logo = null,
    string? Cover = null,
    string? Banner = null,
    string? Hero = null,
    string? Icon = null)
{
    public string? Primary => Logo ?? Cover ?? Banner ?? Hero ?? Icon;
}

/// <summary>The durable overlay generation stored beside the entries. It is written after every
/// successful overlay mutation and read by catalog caches in any process.</summary>
public sealed record LibraryOverlayState(long Version);

/// <summary>Durable overlay records in the shared product store. The entity id is the full
/// <c>GameStatus.Id</c>, so an entry keeps its user adjustments across module reloads and
/// source changes.</summary>
public sealed class LibraryOverlayRepository(IStore store)
{
    public const string Kind = "library.overlay";

    private const string StateKind = "library.overlay.state";
    private const string StateId = "version";

    private static readonly ConditionalWeakTable<IStore, SemaphoreSlim> Gates = new();

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _writeGate =
        Gates.GetValue(store, _ => new SemaphoreSlim(1, 1));

    /// <summary>Reads the durable overlay generation. Every successful write advances it in the
    /// product store, so a catalog in another process sees the change on its next check instead
    /// of serving a stale in-memory list until a TTL expires.</summary>
    public async Task<long> GetVersionAsync(CancellationToken ct = default)
    {
        var state = await store
            .GetAsync<LibraryOverlayState>(StateEntity, ct)
            .ConfigureAwait(false);
        return state?.Version ?? 0;
    }

    public async Task<IReadOnlyDictionary<string, LibraryOverlayEntry>> ListAsync(
        CancellationToken ct = default)
    {
        var entries = new Dictionary<string, LibraryOverlayEntry>(StringComparer.Ordinal);
        await foreach (var (entity, entry) in store
            .QueryAsync<LibraryOverlayEntry>(ct)
            .ConfigureAwait(false))
        {
            if (entity.Kind == Kind)
                entries[entry.EntryId] = entry;
        }

        return entries;
    }

    public Task<LibraryOverlayEntry?> GetAsync(string entryId, CancellationToken ct = default) =>
        store.GetAsync<LibraryOverlayEntry>(Entity(entryId), ct);

    /// <summary>Reads, merges and writes one overlay entry atomically. An atomic store does this
    /// in one transaction; a plain store falls back to the generation-wide write gate.</summary>
    public async Task<LibraryOverlayEntry> UpdateAsync(
        string entryId,
        Func<LibraryOverlayEntry?, LibraryOverlayEntry> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_atomic is not null)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = await GetAsync(entryId, ct).ConfigureAwait(false);
                if (current is null)
                {
                    var candidate = update(null);
                    var added = await _atomic
                        .TryAddAsync(Entity(entryId), candidate, ct)
                        .ConfigureAwait(false);
                    if (added.Written)
                    {
                        await AdvanceCacheAsync(ct).ConfigureAwait(false);
                        return candidate;
                    }
                    if (added.Status != StoreWriteStatus.AlreadyExists)
                        throw new InvalidOperationException(
                            $"Overlay insert failed with status {added.Status}.");
                    continue;
                }

                var updated = await _atomic
                    .UpdateAsync(Entity(entryId), update, ct)
                    .ConfigureAwait(false);
                if (updated.Written)
                {
                    await AdvanceCacheAsync(ct).ConfigureAwait(false);
                    return updated.Value!;
                }
                if (updated.Status != StoreWriteStatus.Missing)
                    throw new InvalidOperationException(
                        $"Overlay update failed with status {updated.Status}.");
            }

            throw new InvalidOperationException(
                $"Overlay entry '{entryId}' changed repeatedly during the update.");
        }

        LibraryOverlayEntry next;
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await GetAsync(entryId, ct).ConfigureAwait(false);
            next = update(current);
            await store.SetAsync(Entity(entryId), next, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        await AdvanceCacheAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<bool> DeleteAsync(string entryId, CancellationToken ct = default)
    {
        bool deleted;
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            deleted = await store
                .DeleteAsync<LibraryOverlayEntry>(Entity(entryId), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        if (deleted)
            await AdvanceCacheAsync(ct).ConfigureAwait(false);
        return deleted;
    }

    /// <summary>The overlay entry is the durable fact; the generation is cache hygiene. A failure
    /// to advance it must not turn a successful overlay write into a command failure. The catalog's
    /// short TTL bounds the stale window when the state write is unavailable.</summary>
    private async Task AdvanceCacheAsync(CancellationToken ct)
    {
        try
        {
            await AdvanceStateAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // The entry is already durable. A later read still rebuilds after the cache TTL.
        }
    }

    private async Task AdvanceStateAsync(CancellationToken ct)
    {
        if (_atomic is not null)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var added = await _atomic
                    .TryAddAsync(StateEntity, new LibraryOverlayState(1), ct)
                    .ConfigureAwait(false);
                if (added.Written)
                    return;
                if (added.Status != StoreWriteStatus.AlreadyExists)
                {
                    throw new InvalidOperationException(
                        $"Overlay version insert failed with status {added.Status}.");
                }

                var updated = await _atomic
                    .UpdateAsync<LibraryOverlayState>(
                        StateEntity,
                        state => state with { Version = state.Version + 1 },
                        ct)
                    .ConfigureAwait(false);
                if (updated.Written)
                    return;
                if (updated.Status != StoreWriteStatus.Missing)
                {
                    throw new InvalidOperationException(
                        $"Overlay version update failed with status {updated.Status}.");
                }
            }

            throw new InvalidOperationException(
                "Overlay version changed repeatedly during the update.");
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await store
                .GetAsync<LibraryOverlayState>(StateEntity, ct)
                .ConfigureAwait(false);
            await store
                .SetAsync(StateEntity, new LibraryOverlayState((current?.Version ?? 0) + 1), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static EntityRef StateEntity => new(StateKind, StateId);

    private static EntityRef Entity(string entryId) => new(Kind, entryId);
}
