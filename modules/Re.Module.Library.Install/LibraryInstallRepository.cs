using Re.Abi;

namespace Re.Module.Library.Install;

/// <summary>Durable installer records in the shared product store. The recipe and journal remain
/// on disk; this record is the cross-command index and last known progress.</summary>
internal sealed class LibraryInstallRepository(IStore store)
{
    internal const string Kind = "library.install";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<LibraryInstallState>> ListAsync(
        CancellationToken ct = default)
    {
        var states = new List<LibraryInstallState>();
        await foreach (var (entity, state) in store.QueryAsync<LibraryInstallState>(ct)
            .ConfigureAwait(false))
        {
            if (entity.Kind == Kind)
                states.Add(state);
        }

        return states
            .OrderByDescending(state => state.UpdatedAt)
            .ThenBy(state => state.RecipeId, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<LibraryInstallState?> GetAsync(string id, CancellationToken ct = default) =>
        store.GetAsync<LibraryInstallState>(Entity(id), ct);

    public async Task SaveAsync(LibraryInstallState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await store.SetAsync(Entity(state.RecipeId), state, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await store.DeleteAsync<LibraryInstallState>(Entity(id), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static EntityRef Entity(string id) => new(Kind, id);
}
