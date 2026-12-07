using Re.Product;
using Re.Steam;

namespace Re.Module.Steam;

/// <summary>A dynamic Steam card source. Steam owns the library, so the launcher must not freeze
/// one discovery at module-load time: an app installed or removed while the daemon runs becomes
/// visible within one short refresh instead of waiting for a module reload. Discovery is local
/// file I/O only and never fetches metadata or starts Steam.</summary>
internal sealed class SteamGameStatusProvider : IGameStatusProvider
{
    /// <summary>How stale a discovered library may be before the next read re-reads it. Five
    /// seconds is long enough to collapse a burst of cards in one surface read and short enough
    /// that a Steam install appears without a restart.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly SteamDiscoveryOptions _options;
    private readonly Func<SteamDiscoveryOptions, SteamEnvironment?> _discover;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private IReadOnlyList<IGameStatus> _cached = [];
    private DateTimeOffset? _refreshedAt;

    internal SteamGameStatusProvider(
        SteamDiscoveryOptions options,
        Func<SteamDiscoveryOptions, SteamEnvironment?>? discover = null,
        TimeProvider? time = null)
    {
        _options = options;
        _discover = discover ?? (static options => SteamEnvironment.DiscoverAll(options));
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_refreshedAt is null || now - _refreshedAt.Value >= RefreshInterval)
            {
                _cached = Discover();
                _refreshedAt = now;
            }

            return Task.FromResult(_cached);
        }
    }

    private IReadOnlyList<IGameStatus> Discover()
    {
        var environment = _discover(_options);
        var client = environment is null ? null : new SteamClient(environment);
        var discovery = environment is null
            ? SteamEnvironment.Describe(_options)
            : new SteamDiscoveryReport(
                environment.Root,
                environment.SearchedRoots,
                environment.Libraries.Select(library => library.Root).ToArray(),
                environment.DiscoveryDetail);
        var catalog = new SteamCatalog(environment, client, discovery);
        return catalog.Games
            .Select(app => (IGameStatus)new SteamGameStatus(catalog, app.AppId))
            .ToArray();
    }
}
