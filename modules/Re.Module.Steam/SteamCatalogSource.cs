using Re.Steam;

namespace Re.Module.Steam;

/// <summary>One discovery result: the local Steam environment, the client wrapper and the report
/// every surface reads. A snapshot is immutable, so one command or card read sees a single,
/// consistent library even when another thread refreshes the source.</summary>
internal sealed class SteamCatalogSnapshot
{
    internal SteamCatalogSnapshot(
        SteamEnvironment? environment,
        SteamClient? client,
        SteamDiscoveryReport discovery)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        Environment = environment;
        Client = client;
        Discovery = discovery;

        SteamApp[] apps = environment is null
            ? []
            : environment.Apps
                .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(app => app.AppId)
                .ToArray();
        Apps = apps;
        Games = apps
            .Where(app => !SteamCatalog.IsSteamTool(app)
                && SteamInstallState.IsPresent(app.InstallState))
            .ToArray();
    }

    /// <summary>The discovered Steam state, or null when Steam is absent.</summary>
    public SteamEnvironment? Environment { get; }

    /// <summary>The client wrapper for the discovered environment, or null when absent.</summary>
    public SteamClient? Client { get; }

    /// <summary>What discovery searched and found; the diagnostic behind the doctor and discovery
    /// lines.</summary>
    public SteamDiscoveryReport Discovery { get; }

    /// <summary>Every manifest Steam can see, ordered by name then id.</summary>
    public IReadOnlyList<SteamApp> Apps { get; }

    /// <summary>The installed, non-tool apps a home-screen card should show.</summary>
    public IReadOnlyList<SteamApp> Games { get; }
}

/// <summary>The one live Steam discovery behind every surface. Commands, cards and doctor read the
/// same snapshot and re-discover together after <see cref="RefreshInterval"/>, so an app installed
/// while the launcher runs appears everywhere on the next read instead of only on cards. Discovery
/// is local file I/O and never fetches metadata or starts Steam. A failed refresh keeps the last
/// known snapshot; a failed first discovery reports the existing
/// <see cref="SteamDiscoveryReport"/> rather than throwing from a surface read.</summary>
internal sealed class SteamCatalogSource
{
    /// <summary>How stale a discovered library may be before the next read re-reads it. Five
    /// seconds is long enough to collapse a burst of cards in one surface read and short enough
    /// that a Steam install appears without a restart.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly SteamDiscoveryOptions? _options;
    private readonly Func<SteamDiscoveryOptions, SteamEnvironment?>? _discover;
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly Lock _gate = new();
    private SteamCatalogSnapshot? _snapshot;
    private DateTimeOffset? _refreshedAt;
    private SteamCatalog? _catalog;

    /// <summary>A live source: re-discovers through the existing environment code, throttled to one
    /// discovery per refresh interval across every reader.</summary>
    internal SteamCatalogSource(
        SteamDiscoveryOptions options,
        Func<SteamDiscoveryOptions, SteamEnvironment?>? discover = null,
        TimeProvider? time = null,
        TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _time = time ?? options.Clock ?? TimeProvider.System;
        _options = options with { Clock = _time };
        _discover = discover ?? (static options => SteamEnvironment.DiscoverAll(options));
        _ttl = ttl ?? RefreshInterval;
    }

    /// <summary>A frozen source for callers that already hold one discovery. It never re-reads the
    /// disk, so the existing constructor seam keeps its deterministic snapshot.</summary>
    internal SteamCatalogSource(SteamCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _options = null;
        _discover = null;
        _ttl = TimeSpan.Zero;
        _snapshot = snapshot;
        _time = TimeProvider.System;
    }

    /// <summary>The single facade shared by commands, cards and doctor.</summary>
    public SteamCatalog Catalog => _catalog ??= new SteamCatalog(this);

    /// <summary>The current snapshot, re-discovered when the refresh interval has elapsed. Never
    /// throws for a discovery failure.</summary>
    public SteamCatalogSnapshot Current()
    {
        if (_discover is null)
            return _snapshot!;

        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_snapshot is null || now - _refreshedAt!.Value >= _ttl)
            {
                _snapshot = Discover();
                _refreshedAt = now;
            }

            return _snapshot!;
        }
    }

    private SteamCatalogSnapshot Discover()
    {
        try
        {
            var environment = _discover!(_options!);
            return environment is null
                ? new SteamCatalogSnapshot(null, null, SteamEnvironment.Describe(_options))
                : new SteamCatalogSnapshot(
                    environment,
                    new SteamClient(environment),
                    new SteamDiscoveryReport(
                        environment.Root,
                        environment.SearchedRoots,
                        environment.Libraries.Select(library => library.Root).ToArray(),
                        environment.DiscoveryDetail));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The last good library is still the truth we can show; retry on the next interval.
            if (_snapshot is not null)
                return _snapshot;

            var report = SteamEnvironment.Describe(_options);
            return new SteamCatalogSnapshot(
                null,
                null,
                report with
                {
                    Detail = $"{report.Detail} Discovery failed: {exception.Message}",
                });
        }
    }
}
