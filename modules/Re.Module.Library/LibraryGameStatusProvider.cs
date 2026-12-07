using Re.Application.Operations;
using Re.Product;

namespace Re.Module.Library;

/// <summary>A dynamic card source over the durable local-game store. The provider reads the
/// repository on every surface read, so importing or removing a recipe changes the home screen
/// without a module reload; it constructs one card wrapper per entry and does not cache them.</summary>
internal sealed class LibraryGameStatusProvider(
    LibraryRepository repository,
    DaemonGateway? daemon) : IGameStatusProvider
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default)
    {
        var games = await repository.ListAsync(ct).ConfigureAwait(false);
        var cards = new IGameStatus[games.Count];
        for (var index = 0; index < games.Count; index++)
        {
            var game = games[index];
            cards[index] = new LibraryGameStatus(repository, daemon, game.Id, game.Name);
        }

        return cards;
    }
}
