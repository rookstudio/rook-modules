using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Re.Abi;
using Re.Product;

namespace Re.Module.Library;

/// <summary>One row in the unified library listing. The first fields keep the shape the local
/// listing already published; the rest describe the platform contribution the row came from.
/// <see cref="Source"/> is the stable origin token (<c>local</c>, <c>steam</c>, <c>recipe</c>,
/// <c>module</c>) and <see cref="Kind"/> is the display bucket.</summary>
public sealed record LibraryEntryView(
    string Id,
    string GameId,
    string Name,
    string? SortName,
    int? Year,
    string? Developer,
    string? Platform,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Tags,
    string Runner,
    string RunnerKind,
    int ProfileCount,
    int LaunchCount,
    bool Favorite,
    bool Hidden,
    bool Ready,
    string Summary,
    DateTimeOffset? LastLaunchedAt,
    long PlaytimeSeconds,
    string? ArtworkPath,
    string Source,
    string Kind,
    string InstallState,
    string? InstallDetail,
    IReadOnlyList<LibraryTargetView> Targets,
    string? SelectedTargetId,
    IReadOnlyList<LibraryStepView> Steps,
    string? Next,
    IReadOnlyList<LauncherInstanceView> Instances,
    string? SelectedInstanceId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyDictionary<string, string> Facts,
    DateTimeOffset? AddedAt = null,
    string? Notes = null,
    bool Stale = false);

/// <summary>One platform target as the library row reads it.</summary>
public sealed record LibraryTargetView(
    string Id,
    string Name,
    string Kind,
    string Isolation,
    string? Version,
    int ContentCount,
    bool Active,
    bool Installed,
    string? Detail,
    IReadOnlyList<string> Capabilities,
    IReadOnlyDictionary<string, string> Facts);

/// <summary>One readiness step in a library row.</summary>
public sealed record LibraryStepView(string Label, bool Done, string? Command);

/// <summary>The unified library listing. The <c>Games</c> property keeps the existing payload
/// shape, so a client reading <c>data.payload.games</c> keeps working while the rows gain
/// source, target and capability fields.</summary>
public sealed record LibraryEntryList(
    IReadOnlyList<LibraryEntryView> Games,
    int Total);

/// <summary>One entry's full platform status plus the catalog projection.</summary>
public sealed record LibraryEntryDetail(LibraryEntryView Entry);

/// <summary>Projects the live game registry and the user overlay into one stable list. The
/// catalog owns no game state: it reads <see cref="IGameStatusRegistry"/>, applies
/// <see cref="LibraryOverlayRepository"/>, and returns the same rows every surface can render. It
/// also keeps one durable last-known projection per game so a failed registry read, or an id a
/// successful read stops reporting because a provider failed, stays visible as stale. A missing
/// id is pruned only after <see cref="SnapshotRetention"/>: the registry isolates a failing
/// provider instead of throwing, so one successful read is not proof that a game was
/// deleted.</summary>
internal sealed class LibraryCatalog(
    IGameStatusRegistry? registry,
    LibraryOverlayRepository overlay,
    IPlayStats? playStats,
    IStore? store = null)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(1);

    private readonly LibrarySnapshotRepository? _snapshots =
        store is null ? null : new LibrarySnapshotRepository(store);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, long OverlayVersion, long RegistryRevision,
        IReadOnlyList<LibraryEntryView> Entries)? _cache;

    /// <summary>How long a snapshot for an id missing from a successful registry read stays
    /// visible as stale before it is pruned. A single successful read is not proof of deletion:
    /// <see cref="IGameStatusRegistry"/> isolates a failing provider instead of throwing, so an
    /// outage looks exactly like an empty provider. The grace window keeps offline cards visible
    /// across that outage while still letting a genuinely removed game disappear.</summary>
    internal static readonly TimeSpan SnapshotRetention = TimeSpan.FromDays(7);

    /// <summary>Invalidates the short list cache after a write the catalog can observe.</summary>
    public void Invalidate() => _cache = null;

    /// <summary>Reads every entry, optionally bypassing the short cache.</summary>
    public async Task<IReadOnlyList<LibraryEntryView>> ListAsync(
        bool refresh = false,
        CancellationToken ct = default)
    {
        if (!refresh && _cache is { } cached
            && await CacheValidAsync(cached, ct).ConfigureAwait(false))
        {
            return cached.Entries;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _cache is { } raced
                && await CacheValidAsync(raced, ct).ConfigureAwait(false))
            {
                return raced.Entries;
            }

            // Read both versions before the build: a registration or overlay edit that lands
            // while the build runs then leaves the cache stale instead of masking the change.
            var overlayVersion = await overlay.GetVersionAsync(ct).ConfigureAwait(false);
            var registryRevision = RegistryRevision;
            var entries = await BuildAsync(ct).ConfigureAwait(false);
            _cache = (DateTimeOffset.UtcNow, overlayVersion, registryRevision, entries);
            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> CacheValidAsync(
        (DateTimeOffset At, long OverlayVersion, long RegistryRevision,
            IReadOnlyList<LibraryEntryView> Entries) cache,
        CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - cache.At >= CacheLifetime)
            return false;
        // A registration change can add or remove a game, so it must not wait for the TTL. A
        // provider's own contents still change without a revision bump, which the TTL covers.
        if (cache.RegistryRevision != RegistryRevision)
            return false;
        return cache.OverlayVersion == await overlay.GetVersionAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The registry revision, or 0 when an older host did not provide a registry; a
    /// missing registry cannot change, so its cache entry stays valid for the whole TTL.</summary>
    private long RegistryRevision => registry?.Revision ?? 0;

    /// <summary>Finds one entry by full id, then by the local short id when the full id misses.</summary>
    public async Task<LibraryEntryView?> FindAsync(
        string id,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var entries = await ListAsync(refresh: true, ct).ConfigureAwait(false);
        return entries.FirstOrDefault(entry =>
                   entry.Id.Equals(id, StringComparison.Ordinal)
                   || entry.GameId.Equals(id, StringComparison.Ordinal))
               ?? entries.FirstOrDefault(entry =>
                   entry.GameId.Equals("library:" + id, StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<LibraryEntryView>> BuildAsync(CancellationToken ct)
    {
        var statuses = await ReadStatusesAsync(ct).ConfigureAwait(false);
        if (statuses is null)
            return await BuildFromSnapshotsAsync(ct).ConfigureAwait(false);

        var overlays = await overlay.ListAsync(ct).ConfigureAwait(false);
        var stats = await ReadStatsAsync(ct).ConfigureAwait(false);

        var projections = await Task.WhenAll(statuses.Select(status =>
            ProjectAsync(status, overlays, stats, ct))).ConfigureAwait(false);
        var live = projections.Select(projection => projection.Entry).ToArray();
        var entries = new List<LibraryEntryView>(live);

        if (registry is not null && _snapshots is not null)
        {
            entries.AddRange(await ReconcileSnapshotsAsync(
                live,
                projections
                    .Where(projection => projection.Healthy)
                    .Select(projection => projection.Entry.GameId)
                    .ToHashSet(StringComparer.Ordinal),
                overlays,
                ct).ConfigureAwait(false));
        }

        return Sort(entries);
    }

    private static LibraryEntryView[] Sort(IEnumerable<LibraryEntryView> entries) => entries
        .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(entry => entry.Id, StringComparer.Ordinal)
        .ToArray();

    /// <summary>Reads the live contributions. A null result means the registry exists but could
    /// not answer; an empty list is a successful read. The two stay distinct so a failed read
    /// never touches snapshots, while a successful read only marks an absent id missing instead of
    /// treating one short list as proof of deletion.</summary>
    private async Task<IReadOnlyList<IGameStatus>?> ReadStatusesAsync(CancellationToken ct)
    {
        if (registry is null)
            return [];
        try
        {
            return await registry.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<LibraryEntryView>> BuildFromSnapshotsAsync(
        CancellationToken ct)
    {
        if (_snapshots is null)
            return [];
        IReadOnlyDictionary<string, LibrarySnapshot> snapshots;
        try
        {
            snapshots = await _snapshots.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return [];
        }

        var overlays = await overlay.ListAsync(ct).ConfigureAwait(false);
        return Sort(snapshots.Values.Select(snapshot =>
            StaleView(
                snapshot,
                overlays.TryGetValue(snapshot.EntryId, out var user) ? user : null)));
    }

    private static LibraryEntryView StaleView(
        LibrarySnapshot snapshot,
        LibraryOverlayEntry? user = null)
    {
        var entry = snapshot.Entry;
        var facts = new Dictionary<string, string>(entry.Facts, StringComparer.Ordinal)
        {
            ["stale"] = "true",
            ["stale.capturedAt"] = snapshot.CapturedAt.ToString(
                "O", CultureInfo.InvariantCulture),
        };
        return entry with
        {
            // A cleared overlay member is null, so fall back to the raw contribution facts, not
            // to the snapshot's already-resolved value (which may contain the cleared overlay).
            SortName = user?.SortName ?? Fact(entry.Facts, "sortName"),
            Categories = user?.Categories ?? ListFact(entry.Facts, "categories"),
            Tags = user?.Tags ?? ListFact(entry.Facts, "tags"),
            Favorite = user?.Favorite ?? BoolFact(entry.Facts, "favorite") ?? false,
            Hidden = user?.Hidden ?? BoolFact(entry.Facts, "hidden") ?? false,
            Notes = user?.Notes ?? Fact(entry.Facts, "notes"),
            ArtworkPath = user?.Artwork?.Primary ?? Fact(entry.Facts, "artwork"),
            Ready = false,
            InstallState = LauncherGameInstallState.Unavailable,
            InstallDetail = "Live status unavailable; showing the last known state.",
            Summary = "Status unavailable: the live game status did not report this game. "
                + "Showing the last known state.",
            Next = "rl library list",
            Facts = facts,
            Stale = true,
        };
    }

    /// <summary>Reconciles the durable snapshots with a successful registry read. A live id
    /// refreshes its snapshot, an id the read no longer reports is marked missing and returned as
    /// a stale row, and only a missing id that has stayed missing past
    /// <see cref="SnapshotRetention"/> is pruned. A steady library costs no snapshot writes, and
    /// missing ids are re-read before marking/pruning so one process cannot overwrite a newer
    /// durable transition from another.</summary>
    private async Task<IReadOnlyList<LibraryEntryView>> ReconcileSnapshotsAsync(
        IReadOnlyList<LibraryEntryView> liveEntries,
        IReadOnlySet<string> healthyIds,
        IReadOnlyDictionary<string, LibraryOverlayEntry> overlays,
        CancellationToken ct)
    {
        var repository = _snapshots;
        if (repository is null)
            return [];

        try
        {
            var stored = await repository.ListAsync(ct).ConfigureAwait(false);
            var cached = stored.ToDictionary(
                pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

            var now = DateTimeOffset.UtcNow;
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in liveEntries)
            {
                live.Add(entry.GameId);
                cached.TryGetValue(entry.GameId, out var current);
                if (!healthyIds.Contains(entry.GameId))
                {
                    // The contribution is present but its inspection failed. Its previous
                    // snapshot is still the last successful projection; keep the content and
                    // clear a stale missing mark because the id did come back.
                    if (current is { MissingSince: not null })
                    {
                        var cleared = current with { MissingSince = null };
                        await repository.WriteAsync(cleared, ct).ConfigureAwait(false);
                        cached[entry.GameId] = cleared;
                    }

                    continue;
                }

                var fingerprint = FingerprintOf(entry);
                if (current is not null
                    && current.Fingerprint == fingerprint
                    && current.MissingSince is null)
                {
                    continue;
                }

                // Re-read immediately before mutation: another process may have refreshed or
                // marked this id since the initial list. The persisted record is the base.
                var persisted = await repository.GetAsync(entry.GameId, ct).ConfigureAwait(false);
                if (persisted is not null
                    && persisted.Fingerprint == fingerprint
                    && persisted.MissingSince is null)
                {
                    cached[entry.GameId] = persisted;
                    continue;
                }

                var snapshot = new LibrarySnapshot(
                    entry.GameId,
                    persisted is not null && persisted.Fingerprint == fingerprint
                        ? persisted.CapturedAt
                        : now,
                    fingerprint,
                    entry);
                await repository.WriteAsync(snapshot, ct).ConfigureAwait(false);
                cached[entry.GameId] = snapshot;
            }

            var stale = new List<LibraryEntryView>();
            foreach (var id in cached.Keys.ToArray())
            {
                if (live.Contains(id))
                    continue;

                // Re-read the durable record before marking or pruning. A process-local cached
                // mark must never overwrite a newer cross-process transition.
                var snapshot = await repository.GetAsync(id, ct).ConfigureAwait(false);
                if (snapshot is null)
                {
                    cached.Remove(id);
                    continue;
                }

                if (snapshot.MissingSince is { } missingSince)
                {
                    if (now - missingSince < SnapshotRetention)
                    {
                        stale.Add(StaleView(
                            snapshot,
                            overlays.TryGetValue(id, out var user) ? user : null));
                        continue;
                    }

                    // The id has been missing across the whole grace window, which is the
                    // evidence that it is genuinely gone rather than a provider outage.
                    await repository.DeleteAsync(id, ct).ConfigureAwait(false);
                    cached.Remove(id);
                    continue;
                }

                var marked = snapshot with { MissingSince = now };
                await repository.WriteAsync(marked, ct).ConfigureAwait(false);
                cached[id] = marked;
                stale.Add(StaleView(
                    marked,
                    overlays.TryGetValue(id, out var staleUser) ? staleUser : null));
            }

            return stale;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Snapshot persistence is durability hygiene; a broken store must not hide the live
            // library. The next successful build retries from the durable rows.
            return [];
        }
    }

    private static string FingerprintOf(LibraryEntryView entry) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entry)));

    private async Task<IReadOnlyDictionary<string, GameStats>> ReadStatsAsync(
        CancellationToken ct)
    {
        if (playStats is null)
            return new Dictionary<string, GameStats>(StringComparer.Ordinal);
        try
        {
            var games = await playStats.ListGamesAsync(ct).ConfigureAwait(false);
            var stats = games.ToDictionary(game => game.GameId, StringComparer.Ordinal);
            var running = await playStats.RunningAsync(ct).ConfigureAwait(false);
            foreach (var session in running)
            {
                if (stats.TryGetValue(session.GameId, out var existing))
                {
                    stats[session.GameId] = existing with
                    {
                        SessionCount = existing.SessionCount + 1,
                        LastPlayedAt = session.StartedAt,
                        CurrentSession = session,
                    };
                }
                else
                {
                    stats[session.GameId] = new GameStats(
                        session.GameId,
                        session.GameName,
                        session.DurationSeconds,
                        SessionCount: 1,
                        FirstPlayedAt: session.StartedAt,
                        LastPlayedAt: session.StartedAt,
                        LastSessionSeconds: 0,
                        LongestSessionSeconds: 0,
                        Instances: [])
                    {
                        CurrentSession = session,
                    };
                }
            }

            return stats;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Play-time is observability. A broken ledger must not hide the library.
            return new Dictionary<string, GameStats>(StringComparer.Ordinal);
        }
    }

    private static async Task<(LibraryEntryView Entry, bool Healthy)> ProjectAsync(
        IGameStatus contribution,
        IReadOnlyDictionary<string, LibraryOverlayEntry> overlays,
        IReadOnlyDictionary<string, GameStats> stats,
        CancellationToken ct)
    {
        GameStatus status;
        var healthy = true;
        try
        {
            status = await contribution.InspectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            healthy = false;
            status = new GameStatus(
                contribution.Id,
                contribution.DisplayName,
                Ready: false,
                Summary: "Status read failed: " + exception.Message,
                Steps: []);
        }

        overlays.TryGetValue(status.Id, out var user);
        stats.TryGetValue(status.Id, out var play);
        var facts = status.Facts;
        var targets = status.Targets.Count > 0
            ? status.Targets
            : status.Instances
                .Select(instance => GameTargetProjection.FromInstance(
                    instance, status.DisplayName))
                .ToArray();
        var source = SourceOf(status);
        return (new LibraryEntryView(
            ShortIdOf(status.Id, source),
            status.Id,
            status.DisplayName,
            user?.SortName ?? Fact(facts, "sortName"),
            IntFact(facts, "year"),
            Fact(facts, "developer"),
            Fact(facts, "platform"),
            ListFact(facts, "genres"),
            user?.Categories ?? ListFact(facts, "categories"),
            user?.Tags ?? ListFact(facts, "tags"),
            Fact(facts, "runner") ?? "",
            Fact(facts, "runnerKind") ?? "",
            IntFact(facts, "profileCount") ?? 0,
            play?.SessionCount ?? IntFact(facts, "launchCount") ?? 0,
            user?.Favorite ?? BoolFact(facts, "favorite") ?? false,
            user?.Hidden ?? BoolFact(facts, "hidden") ?? false,
            status.Ready,
            status.Summary,
            play?.LastPlayedAt ?? DateTimeFact(facts, "lastLaunchedAt"),
            play?.TotalSeconds ?? LongFact(facts, "playtimeSeconds") ?? 0,
            user?.Artwork?.Primary ?? Fact(facts, "artwork"),
            source,
            KindOf(source, facts),
            status.InstallState,
            status.InstallDetail,
            targets.Select(TargetView).ToArray(),
            status.SelectedInstanceId,
            status.Steps.Select(step => new LibraryStepView(
                step.Label, step.Done, step.Command)).ToArray(),
            status.Next,
            status.Instances,
            status.SelectedInstanceId,
            CapabilitiesOf(status.Capabilities),
            facts,
            DateTimeFact(facts, "addedAt"),
            user?.Notes ?? Fact(facts, "notes")),
            healthy);
    }

    private static string ShortIdOf(string id, string source) =>
        source == "local" && id.StartsWith("library:", StringComparison.Ordinal)
            ? id["library:".Length..]
            : id;

    private static LibraryTargetView TargetView(GameTarget target) => new(
        target.Id,
        target.Name,
        target.Kind.ToString(),
        target.Isolation.ToString(),
        target.Version,
        target.ContentCount,
        target.Active,
        target.Installed,
        target.Detail,
        target.Capabilities,
        target.Facts);

    private static string SourceOf(GameStatus status)
    {
        var declared = Fact(status.Facts, "source");
        if (!string.IsNullOrWhiteSpace(declared))
            return declared;
        if (status.Id.StartsWith("library:", StringComparison.Ordinal))
            return "local";
        if (status.Id.StartsWith("steam:", StringComparison.Ordinal))
            return "steam";
        if (!string.IsNullOrWhiteSpace(status.Capabilities.ExternalStore))
            return status.Capabilities.ExternalStore!;
        return "module";
    }

    private static string KindOf(
        string source,
        IReadOnlyDictionary<string, string> facts) =>
        Fact(facts, "kind")
        ?? source switch
        {
            "local" => "local",
            "steam" => "store",
            "recipe" => "recipe",
            _ => "module",
        };

    private static IReadOnlyList<string> CapabilitiesOf(GameCapabilities capabilities)
    {
        var values = new List<string>(6);
        if (capabilities.ContributesInstances) values.Add("instances");
        if (capabilities.UsesAccounts) values.Add("accounts");
        if (capabilities.HasMods) values.Add("mods");
        if (capabilities.ManagesInstall) values.Add("install");
        if (capabilities.ManagesLaunch) values.Add("launch");
        if (capabilities.RequiresCurrentVersion) values.Add("current-version");
        if (capabilities.ExternalStore is { Length: > 0 } store)
            values.Add("store:" + store);
        return values;
    }

    private static string? Fact(IReadOnlyDictionary<string, string> facts, string key) =>
        facts.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    private static IReadOnlyList<string> ListFact(
        IReadOnlyDictionary<string, string> facts,
        string key)
    {
        var value = Fact(facts, key);
        return string.IsNullOrEmpty(value)
            ? []
            : value.Split('\u001f', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool? BoolFact(IReadOnlyDictionary<string, string> facts, string key) =>
        bool.TryParse(Fact(facts, key), out var value) ? value : null;

    private static int? IntFact(IReadOnlyDictionary<string, string> facts, string key) =>
        int.TryParse(Fact(facts, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static long? LongFact(IReadOnlyDictionary<string, string> facts, string key) =>
        long.TryParse(Fact(facts, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static DateTimeOffset? DateTimeFact(
        IReadOnlyDictionary<string, string> facts,
        string key) =>
        DateTimeOffset.TryParse(
            Fact(facts, key),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var value)
            ? value
            : null;
}
