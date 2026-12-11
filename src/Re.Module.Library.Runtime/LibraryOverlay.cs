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

/// <summary>Durable overlay records in the shared product store. The entity id is the full
/// <c>GameStatus.Id</c>, so an entry keeps its user adjustments across module reloads and
/// source changes.</summary>
public sealed class LibraryOverlayRepository(IStore store)
{
    public const string Kind = "library.overlay";

    private sealed class State
    {
        public long Version;
    }

    private static readonly ConditionalWeakTable<IStore, SemaphoreSlim> Gates = new();
    private static readonly ConditionalWeakTable<IStore, State> States = new();

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _writeGate =
        Gates.GetValue(store, _ => new SemaphoreSlim(1, 1));
    private readonly State _state = States.GetValue(store, _ => new State());

    /// <summary>A monotonic version shared by every repository instance over this store. Callers
    /// can cache a derived view and rebuild when a write through any instance advances it.</summary>
    public long Version => Interlocked.Read(ref _state.Version);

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
                        Advance();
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
                    Advance();
                    return updated.Value!;
                }
                if (updated.Status != StoreWriteStatus.Missing)
                    throw new InvalidOperationException(
                        $"Overlay update failed with status {updated.Status}.");
            }

            throw new InvalidOperationException(
                $"Overlay entry '{entryId}' changed repeatedly during the update.");
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await GetAsync(entryId, ct).ConfigureAwait(false);
            var next = update(current);
            await store.SetAsync(Entity(entryId), next, ct).ConfigureAwait(false);
            Advance();
            return next;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string entryId, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var deleted = await store
                .DeleteAsync<LibraryOverlayEntry>(Entity(entryId), ct)
                .ConfigureAwait(false);
            if (deleted)
                Advance();
            return deleted;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void Advance() => Interlocked.Increment(ref _state.Version);

    private static EntityRef Entity(string entryId) => new(Kind, entryId);
}
