using Re.Abi;

namespace Re.Module.Library;

/// <summary>One user-owned adjustment to any game entry, keyed by the platform's stable
/// <c>GameStatus.Id</c>. A null member means the entry has no overlay opinion and the catalog
/// falls back to the contribution's facts. The record is deliberately local: a game module never
/// reads or writes it, and removing the library module leaves the contribution untouched.</summary>
internal sealed record LibraryOverlayEntry(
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
internal sealed record LibraryOverlayArtwork(
    string? Logo = null,
    string? Cover = null,
    string? Banner = null,
    string? Hero = null,
    string? Icon = null)
{
    internal string? Primary => Logo ?? Cover ?? Banner ?? Hero ?? Icon;
}

/// <summary>Durable overlay records in the shared product store. The entity id is the full
/// <c>GameStatus.Id</c>, so an entry keeps its user adjustments across module reloads and
/// source changes.</summary>
internal sealed class LibraryOverlayRepository(IStore store)
{
    internal const string Kind = "library.overlay";

    private readonly SemaphoreSlim _writeGate = new(1, 1);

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

    public async Task SaveAsync(LibraryOverlayEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await store.SetAsync(Entity(entry.EntryId), entry, ct).ConfigureAwait(false);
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
            return await store
                .DeleteAsync<LibraryOverlayEntry>(Entity(entryId), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static EntityRef Entity(string entryId) => new(Kind, entryId);
}
