using Re.Product;
using Re.Steam;

namespace Re.Module.Steam;

/// <summary>A dynamic Steam card source over the shared <see cref="SteamCatalogSource"/>. Steam
/// owns the library, so the launcher must not freeze one discovery at module-load time: an app
/// installed or removed while the daemon runs becomes visible within one short refresh instead of
/// waiting for a module reload. The provider reads the same snapshot as commands and doctor, so
/// one refresh updates every surface together. Discovery is local file I/O only and never fetches
/// metadata or starts Steam.</summary>
internal sealed class SteamGameStatusProvider : IGameStatusProvider
{
    private readonly SteamCatalogSource _source;
    private readonly Lock _gate = new();
    private SteamCatalogSnapshot? _snapshot;
    private IReadOnlyList<IGameStatus> _cards = [];

    /// <summary>Builds a live source from discovery options. This keeps the existing constructor
    /// seam for callers that configure discovery directly.</summary>
    internal SteamGameStatusProvider(
        SteamDiscoveryOptions options,
        Func<SteamDiscoveryOptions, SteamEnvironment?>? discover = null,
        TimeProvider? time = null)
        : this(new SteamCatalogSource(options, discover, time))
    {
    }

    internal SteamGameStatusProvider(SteamCatalogSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>How stale a discovered library may be before the next read re-reads it. The TTL
    /// lives on the shared source; this alias keeps the existing provider seam readable.</summary>
    internal static TimeSpan RefreshInterval => SteamCatalogSource.RefreshInterval;

    /// <inheritdoc />
    public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var catalog = _source.Catalog;
        var snapshot = _source.Current();
        lock (_gate)
        {
            if (!ReferenceEquals(snapshot, _snapshot))
            {
                var games = snapshot.Games;
                var cards = new IGameStatus[games.Count];
                for (var index = 0; index < games.Count; index++)
                    cards[index] = new SteamGameStatus(catalog, games[index].AppId);
                _cards = cards;
                _snapshot = snapshot;
            }

            return Task.FromResult(_cards);
        }
    }
}
