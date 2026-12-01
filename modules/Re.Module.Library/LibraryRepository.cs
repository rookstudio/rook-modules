using Re.Abi;

namespace Re.Module.Library;

/// <summary>Durable local-game entries in the shared product store. The store is the same SQLite
/// component database the rest of the launcher uses, so removing the module does not delete a
/// person's library and adding it back finds the same entries. One repository instance serializes
/// its own writes so a daemon command cannot interleave an add with a rename.</summary>
internal sealed class LibraryRepository(IStore store)
{
    internal const string Kind = "library.game";

    private readonly SemaphoreSlim _writeGate = new(1, 1);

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

    /// <summary>Adds only when the id is still free. The check and write share the repository gate
    /// so two commands in one module process cannot both create the same id.</summary>
    public async Task<bool> TryAddAsync(LocalGame game, CancellationToken ct = default)
    {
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

    /// <summary>Reads and updates one record under the same gate. Returns null when the entry was
    /// removed while the caller was preparing the update.</summary>
    public async Task<LocalGame?> UpdateAsync(
        string id,
        Func<LocalGame, LocalGame> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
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

    public Task SaveAsync(LocalGame game, CancellationToken ct = default) =>
        WriteAsync(() => store.SetAsync(Entity(game.Id), game, ct), ct);

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        WriteAsync(() => store.DeleteAsync<LocalGame>(Entity(id), ct), ct);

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
