using Re.Abi;

namespace Re.Module.Library;

/// <summary>One durable projection of a library row, keyed by the platform's stable
/// <c>GameStatus.Id</c>. The record is library-owned: it holds the last projection that was
/// successfully read, so a surface can keep showing a row when the live registry cannot be
/// read. <see cref="Fingerprint"/> is derived from <see cref="Entry"/> and lets the catalog skip
/// a write when the projection did not change. <see cref="CapturedAt"/> is the time of the last
/// successful projection, not the time of the last read. <see cref="MissingSince"/> is set when a
/// successful registry read no longer reports the id; the row stays visible as stale until that
/// field is older than the catalog's retention window, because a provider failure is reported as
/// an empty provider rather than an exception.</summary>
public sealed record LibrarySnapshot(
    string EntryId,
    DateTimeOffset CapturedAt,
    string Fingerprint,
    LibraryEntryView Entry,
    DateTimeOffset? MissingSince = null);

/// <summary>Durable snapshot records in the shared product store. An entry keeps its last-known
/// projection across module reloads and process restarts; the catalog never treats the snapshot
/// as live state, only as the row to show while the registry is unavailable.</summary>
internal sealed class LibrarySnapshotRepository(IStore store)
{
    /// <summary>The store kind for library snapshots. It is distinct from the overlay and from
    /// every game module's own state.</summary>
    public const string Kind = "library.snapshot";

    public Task<LibrarySnapshot?> GetAsync(string entryId, CancellationToken ct = default) =>
        store.GetAsync<LibrarySnapshot>(Entity(entryId), ct);

    public async Task<IReadOnlyDictionary<string, LibrarySnapshot>> ListAsync(
        CancellationToken ct = default)
    {
        var entries = new Dictionary<string, LibrarySnapshot>(StringComparer.Ordinal);
        await foreach (var (entity, snapshot) in store
            .QueryAsync<LibrarySnapshot>(ct)
            .ConfigureAwait(false))
        {
            if (entity.Kind == Kind)
                entries[snapshot.EntryId] = snapshot;
        }

        return entries;
    }

    public Task WriteAsync(LibrarySnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return store.SetAsync(Entity(snapshot.EntryId), snapshot, ct);
    }

    public Task<bool> DeleteAsync(string entryId, CancellationToken ct = default) =>
        store.DeleteAsync<LibrarySnapshot>(Entity(entryId), ct);

    private static EntityRef Entity(string entryId) => new(Kind, entryId);
}
