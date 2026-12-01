using Re.Abi;

namespace Re.Module.Library;

/// <summary>Durable local-game entries in the shared product store. The store is the same SQLite
/// component database the rest of the launcher uses, so removing the module does not delete a
/// person's library and adding it back finds the same entries.</summary>
internal sealed class LibraryRepository(IStore store)
{
    internal const string Kind = "library.game";

    public async Task<IReadOnlyList<LocalGame>> ListAsync(CancellationToken ct = default)
    {
        var games = new List<LocalGame>();
        await foreach (var (_, game) in store.QueryAsync<LocalGame>(ct).ConfigureAwait(false))
            games.Add(game);
        return games
            .OrderBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(game => game.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<LocalGame?> GetAsync(string id, CancellationToken ct = default) =>
        store.GetAsync<LocalGame>(Entity(id), ct);

    public Task SaveAsync(LocalGame game, CancellationToken ct = default) =>
        store.SetAsync(Entity(game.Id), game, ct);

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        store.DeleteAsync<LocalGame>(Entity(id), ct);

    private static EntityRef Entity(string id) => new(Kind, id);
}
