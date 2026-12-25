using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Re.Abi;
using Re.Application.Product;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>One row in the unified library listing. The first fields keep the shape the local
/// listing already published; the rest describe the platform contribution the row came from.
/// <see cref="Source"/> is the stable origin token (<see cref="GameCardSources"/>) and
/// <see cref="Kind"/> is the display bucket. <see cref="ExternalIdentity"/> is the shared merge
/// key: healthy cards that name the same external identity collapse to the highest-precedence
/// source (module &gt; recipe &gt; local &gt; store).</summary>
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
    bool Stale = false)
{
    /// <summary>The external store that currently owns the install, when one does.</summary>
    public string? OwningStore { get; init; }

    /// <summary>The external-store identity shared with another card for the same install, or
    /// null when the card has no cross-source merge key.</summary>
    public GameExternalIdentity? ExternalIdentity { get; init; }

    /// <summary>The contribution's own card image, before any user overlay override. Kept raw in
    /// snapshots so a stale surface can still apply or clear individual overlay roles.</summary>
    public ImageRef? SourceImage { get; init; }

    /// <summary>The contribution's own title and scene artwork before any user overlay override.</summary>
    public GameBranding? SourceBranding { get; init; }
}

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
    IReadOnlyDictionary<string, string> Facts)
{
    /// <summary>The projected live play state for this target, when the platform ledger has
    /// data for it. Null means no recorded/current activity.</summary>
    public LauncherInstanceActivity? Activity { get; init; }
}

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
    IStore? store = null,
    LibraryReadModelPublisher? readModelPublisher = null,
    Func<GameExternalIdentity, LibraryExternalArtwork?>? externalArtwork = null)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(1);

    private readonly LibrarySnapshotRepository? _snapshots =
        store is null ? null : new LibrarySnapshotRepository(store);
    private readonly LibraryReadModelPublisher? _readModelPublisher = readModelPublisher;
    private static readonly IReadOnlyDictionary<string, string> EmptyAliases =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, long OverlayVersion, long RegistryRevision,
        IReadOnlyList<LibraryEntryView> Entries)? _cache;
    private IReadOnlyDictionary<string, string> _aliasLookup = EmptyAliases;
    private IReadOnlyDictionary<string, string> _aliasEntries = EmptyAliases;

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

    /// <summary>Finds one entry by full id, by the local short id, or by a losing card's alias
    /// that resolves to the canonical winner of the same external identity.</summary>
    public async Task<LibraryEntryView?> FindAsync(
        string id,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var entries = await ListAsync(refresh: true, ct).ConfigureAwait(false);
        return Resolve(entries, _aliasLookup, id);
    }

    /// <summary>Reads the current rows together with the alias maps built with them, so one
    /// surface or edit pass resolves every id and alias against the same catalog snapshot.</summary>
    internal async Task<LibraryCatalogIndex> IndexAsync(
        bool refresh = false,
        CancellationToken ct = default)
    {
        var entries = await ListAsync(refresh, ct).ConfigureAwait(false);
        return new LibraryCatalogIndex(entries, _aliasLookup, _aliasEntries);
    }

    /// <summary>The full game ids of losing cards that alias <paramref name="canonicalId"/>. An
    /// overlay write under the canonical id migrates their user-owned fields first.</summary>
    internal IReadOnlyList<string> AliasedEntryIds(string canonicalId) =>
        _aliasEntries
            .Where(pair => pair.Value.Equals(canonicalId, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

    internal static LibraryEntryView? Resolve(
        IReadOnlyList<LibraryEntryView> entries,
        IReadOnlyDictionary<string, string> aliasLookup,
        string id)
    {
        var direct = entries.FirstOrDefault(entry =>
                         entry.Id.Equals(id, StringComparison.Ordinal)
                         || entry.GameId.Equals(id, StringComparison.Ordinal))
                     ?? entries.FirstOrDefault(entry =>
                         entry.GameId.Equals("library:" + id, StringComparison.Ordinal));
        if (direct is not null)
            return direct;
        var canonical = aliasLookup.TryGetValue(id, out var alias)
            ? alias
            : aliasLookup.TryGetValue("library:" + id, out var prefixed)
                ? prefixed
                : null;
        return canonical is null
            ? null
            : entries.FirstOrDefault(entry =>
                entry.GameId.Equals(canonical, StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<LibraryEntryView>> BuildAsync(CancellationToken ct)
    {
        var statuses = await ReadStatusesAsync(ct).ConfigureAwait(false);
        if (statuses is null)
            return await BuildFromSnapshotsAsync(ct).ConfigureAwait(false);

        var overlays = await overlay.ListAsync(ct).ConfigureAwait(false);
        var stats = await GameStatusPlayProjection.ReadAllAsync(playStats, ct).ConfigureAwait(false);

        var projections = await Task.WhenAll(statuses.Select(status =>
            ProjectAsync(status, overlays, stats, ct))).ConfigureAwait(false);
        var merged = MergeProjections(projections, overlays, externalArtwork);
        _aliasLookup = merged.AliasLookup;
        _aliasEntries = merged.AliasEntries;
        var live = merged.Live.Select(projection => projection.Entry).ToArray();
        var entries = new List<LibraryEntryView>(live);

        if (registry is not null && _snapshots is not null)
        {
            entries.AddRange(await ReconcileSnapshotsAsync(
                live,
                merged.Live
                    .Where(projection => projection.Healthy)
                    .Select(projection => projection.Entry.GameId)
                    .ToHashSet(StringComparer.Ordinal),
                overlays,
                merged.AliasEntries,
                merged.WinnerByIdentity,
                ct).ConfigureAwait(false));
        }

        var sorted = Sort(entries);
        if (registry is not null)
            LibraryReadModelProjection.Publish(_readModelPublisher, sorted, merged.AliasLookup);
        return sorted;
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
        _aliasLookup = EmptyAliases;
        _aliasEntries = EmptyAliases;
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
            ArtworkPath = user?.Artwork?.Primary
                ?? Fact(entry.Facts, "artwork")
                ?? (LibraryArtwork.ValidImage(entry.SourceImage) ? entry.SourceImage!.Source : null),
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
        IReadOnlyDictionary<string, string> aliases,
        IReadOnlyDictionary<string, string> winnerByIdentity,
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

                // A losing card is covered by the live canonical winner. Delete its snapshot so
                // a provider outage cannot resurrect the duplicate as a stale row later.
                if (aliases.ContainsKey(id) || CoveredByIdentity(snapshot, winnerByIdentity))
                {
                    await repository.DeleteAsync(id, ct).ConfigureAwait(false);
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

        status = GameStatusPlayProjection.Apply(status, stats);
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
            play is null
                ? IntFact(facts, "launchCount") ?? 0
                : play.SessionCount + (play.CurrentSession is null ? 0 : 1),
            user?.Favorite ?? BoolFact(facts, "favorite") ?? false,
            user?.Hidden ?? BoolFact(facts, "hidden") ?? false,
            status.Ready,
            status.Summary,
            play?.LastPlayedAt ?? DateTimeFact(facts, "lastLaunchedAt"),
            play?.TotalSeconds ?? LongFact(facts, "playtimeSeconds") ?? 0,
            user?.Artwork?.Primary ?? Fact(facts, "artwork"),
            source,
            KindOf(status, source, facts),
            status.InstallState,
            status.InstallDetail,
            targets.Select(TargetView).ToArray(),
            status.SelectedInstanceId ?? targets.FirstOrDefault(target => target.Active)?.Id,
            status.Steps.Select(step => new LibraryStepView(
                step.Label, step.Done, step.Command)).ToArray(),
            status.Next,
            status.Instances,
            status.SelectedInstanceId,
            CapabilitiesOf(status.Capabilities),
            facts,
            DateTimeFact(facts, "addedAt"),
            user?.Notes ?? Fact(facts, "notes"))
        {
            OwningStore = status.OwningStore,
            ExternalIdentity = status.ExternalIdentity,
            SourceImage = status.Image,
            SourceBranding = status.Branding,
        },
            healthy);
    }

    private sealed record MergeResult(
        IReadOnlyList<(LibraryEntryView Entry, bool Healthy)> Live,
        IReadOnlyDictionary<string, string> AliasLookup,
        IReadOnlyDictionary<string, string> AliasEntries,
        IReadOnlyDictionary<string, string> WinnerByIdentity);

    /// <summary>Collapses healthy cards that share one non-null external identity. The winner is
    /// the lowest <see cref="GameCardSources.Rank"/> (module, then recipe, then local, then
    /// store), with source token and game id as deterministic tie-breakers. The winner keeps its
    /// game id; every loser becomes an alias and its overlay fields are merged under the winner's
    /// precedence.</summary>
    private static MergeResult MergeProjections(
        IReadOnlyList<(LibraryEntryView Entry, bool Healthy)> projections,
        IReadOnlyDictionary<string, LibraryOverlayEntry> overlays,
        Func<GameExternalIdentity, LibraryExternalArtwork?>? externalArtwork)
    {
        var losersByWinner = new Dictionary<string, List<LibraryEntryView>>(StringComparer.Ordinal);
        var loserIds = new HashSet<string>(StringComparer.Ordinal);
        var winners = new HashSet<string>(StringComparer.Ordinal);
        var winnerByIdentity = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliasLookup = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliasEntries = new Dictionary<string, string>(StringComparer.Ordinal);

        var groups = new Dictionary<string, List<(LibraryEntryView Entry, bool Healthy)>>(
            StringComparer.Ordinal);
        foreach (var projection in projections)
        {
            if (!projection.Healthy || IdentityKey(projection.Entry.ExternalIdentity) is not { } key)
                continue;
            if (!groups.TryGetValue(key, out var group))
                groups[key] = group = [];
            group.Add(projection);
        }

        // A module may own a companion in the same store. Never fold another
        // game, a recipe or a disputed claim into it.
        var companions = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, group) in groups)
        {
            foreach (var (entry, _) in group)
            {
                if (entry.Source != GameCardSources.Module
                    || Fact(entry.Facts, "library.companion") is not { Length: > 0 } value
                    || IdentityKey(new GameExternalIdentity(entry.ExternalIdentity!.Kind, value)) is not { } other
                    || key == other) continue;
                if (!companions.TryAdd(other, key)) companions[other] = null;
            }
        }
        foreach (var (other, owner) in companions)
        {
            if (owner is null) continue;
            if (groups.TryGetValue(other, out var apps))
            {
                if (apps.Any(app => app.Entry.Source != GameCardSources.Store)) continue;
                groups[owner].AddRange(apps);
                groups.Remove(other);
            }
            winnerByIdentity[other] = groups[owner].First(app => app.Entry.Source == GameCardSources.Module).Entry.GameId;
        }

        foreach (var (key, group) in groups)
        {
            if (group.Count == 1)
            {
                winnerByIdentity[key] = group[0].Entry.GameId;
                continue;
            }

            var ordered = group
                .OrderBy(projection => GameCardSources.Rank(projection.Entry.Source))
                .ThenBy(projection => projection.Entry.Source, StringComparer.Ordinal)
                .ThenBy(projection => projection.Entry.GameId, StringComparer.Ordinal)
                .ToArray();
            var winner = ordered[0];
            winners.Add(winner.Entry.GameId);
            winnerByIdentity[key] = winner.Entry.GameId;
            var losers = new List<LibraryEntryView>(ordered.Length - 1);
            for (var index = 1; index < ordered.Length; index++)
            {
                var loser = ordered[index].Entry;
                losers.Add(loser);
                loserIds.Add(loser.GameId);
                aliasEntries[loser.GameId] = winner.Entry.GameId;
                aliasLookup[loser.GameId] = winner.Entry.GameId;
                if (!loser.Id.Equals(loser.GameId, StringComparison.Ordinal))
                    aliasLookup[loser.Id] = winner.Entry.GameId;
            }

            losersByWinner[winner.Entry.GameId] = losers;
        }

        var live = new List<(LibraryEntryView Entry, bool Healthy)>(projections.Count);
        foreach (var projection in projections)
        {
            var entry = projection.Entry;
            if (projection.Healthy
                && IdentityKey(entry.ExternalIdentity) is not null
                && loserIds.Contains(entry.GameId))
            {
                continue;
            }

            if (projection.Healthy
                && winners.Contains(entry.GameId)
                && losersByWinner.TryGetValue(entry.GameId, out var losers))
            {
                var withArtwork = ApplySourceArtwork(entry, losers, externalArtwork);
                var winnerOverlay = overlays.GetValueOrDefault(entry.GameId);
                var combined = MergeOverlays(
                    winnerOverlay,
                    losers.Select(loser => overlays.GetValueOrDefault(loser.GameId))
                        .Where(item => item is not null)
                        .Select(item => item!));
                live.Add((ApplyOverlay(withArtwork, combined), projection.Healthy));
                continue;
            }

            live.Add(projection.Healthy
                ? (ApplySourceArtwork(entry, [], externalArtwork), projection.Healthy)
                : projection);
        }

        return new MergeResult(live, aliasLookup, aliasEntries, winnerByIdentity);
    }

    /// <summary>Adds the artwork of losing alias cards (store covers, logos and scenes) and, for a
    /// <c>steam-app</c> identity with no store row, the local Steam cache to a card whose own
    /// contribution has none or only a generated square icon. The winner keeps its own real
    /// artwork and overlay-opinion fields; a real cover always outranks an icon.</summary>
    private static LibraryEntryView ApplySourceArtwork(
        LibraryEntryView entry,
        IReadOnlyList<LibraryEntryView> losers,
        Func<GameExternalIdentity, LibraryExternalArtwork?>? externalArtwork)
    {
        var images = new List<ImageRef?>(losers.Count + 2)
        {
            LibraryArtwork.SourceImageOf(entry),
        };
        var brandings = new List<GameBranding?>(losers.Count + 2)
        {
            entry.SourceBranding,
        };
        foreach (var loser in losers)
        {
            images.Add(LibraryArtwork.SourceImageOf(loser));
            brandings.Add(loser.SourceBranding);
        }

        var image = LibraryArtwork.SelectImage(images);
        var branding = LibraryArtwork.MergeBranding(brandings);
        var storeCardPresent = string.Equals(
                entry.Source,
                GameCardSources.Store,
                StringComparison.Ordinal)
            || losers.Any(loser => string.Equals(
                loser.Source,
                GameCardSources.Store,
                StringComparison.Ordinal));
        if (externalArtwork is not null
            && !storeCardPresent
            && entry.ExternalIdentity is { } identity
            && NeedsExternalArtwork(image, branding)
            && externalArtwork(identity) is { } external)
        {
            images.Add(external.Image);
            brandings.Add(external.Branding);
            image = LibraryArtwork.SelectImage(images);
            branding = LibraryArtwork.MergeBranding(brandings);
        }

        var artworkPath = LibraryArtwork.ValidPath(entry.ArtworkPath)
            ? entry.ArtworkPath
            : LibraryArtwork.ValidImage(image)
                ? image!.Source
                : null;
        if (ReferenceEquals(image, entry.SourceImage)
            && Equals(branding, entry.SourceBranding)
            && string.Equals(artworkPath, entry.ArtworkPath, StringComparison.Ordinal))
        {
            return entry;
        }
        return entry with
        {
            SourceImage = image,
            SourceBranding = branding,
            ArtworkPath = artworkPath,
        };
    }

    private static bool NeedsExternalArtwork(ImageRef? image, GameBranding? branding) =>
        !LibraryArtwork.ValidImage(image)
        || image!.Role == ImageRole.Icon
        || !LibraryArtwork.ValidImage(branding?.Logo)
        || !LibraryArtwork.ValidImage(branding?.Backdrop);

    /// <summary>Merges overlay records field by field with <paramref name="winner"/> first and
    /// losers in game-id order. A null member means "no opinion", so the first source that has a
    /// value for that member wins.</summary>
    internal static LibraryOverlayEntry? MergeOverlays(
        LibraryOverlayEntry? winner,
        IEnumerable<LibraryOverlayEntry> losers)
    {
        var sources = new List<LibraryOverlayEntry>(4);
        if (winner is not null)
            sources.Add(winner);
        sources.AddRange(losers
            .Where(item => item is not null)
            .OrderBy(item => item.EntryId, StringComparer.Ordinal));
        if (sources.Count == 0)
            return null;

        bool? favorite = null;
        bool? hidden = null;
        string? sortName = null;
        IReadOnlyList<string>? categories = null;
        IReadOnlyList<string>? tags = null;
        string? notes = null;
        DateTimeOffset? updatedAt = null;
        foreach (var source in sources)
        {
            favorite ??= source.Favorite;
            hidden ??= source.Hidden;
            sortName ??= source.SortName;
            categories ??= source.Categories;
            tags ??= source.Tags;
            notes ??= source.Notes;
            updatedAt ??= source.UpdatedAt;
        }

        return new LibraryOverlayEntry(
            sources[0].EntryId,
            favorite,
            hidden,
            sortName,
            categories,
            tags,
            notes,
            MergeArtwork(sources),
            updatedAt);
    }

    private static LibraryOverlayArtwork? MergeArtwork(
        IReadOnlyList<LibraryOverlayEntry> sources)
    {
        var artwork = new LibraryOverlayArtwork(
            Role(item => item.Logo),
            Role(item => item.Cover),
            Role(item => item.Banner),
            Role(item => item.Hero),
            Role(item => item.Icon));
        return artwork.Logo is null && artwork.Cover is null && artwork.Banner is null
            && artwork.Hero is null && artwork.Icon is null
            ? null
            : artwork;

        string? Role(Func<LibraryOverlayArtwork, string?> selector)
        {
            foreach (var source in sources)
            {
                if (source.Artwork is { } values && selector(values) is { Length: > 0 } value)
                    return value;
            }

            return null;
        }
    }

    private static LibraryEntryView ApplyOverlay(
        LibraryEntryView entry,
        LibraryOverlayEntry? user)
    {
        if (user is null)
            return entry;
        var facts = entry.Facts;
        return entry with
        {
            SortName = user.SortName ?? Fact(facts, "sortName"),
            Categories = user.Categories ?? ListFact(facts, "categories"),
            Tags = user.Tags ?? ListFact(facts, "tags"),
            Favorite = user.Favorite ?? BoolFact(facts, "favorite") ?? false,
            Hidden = user.Hidden ?? BoolFact(facts, "hidden") ?? false,
            Notes = user.Notes ?? Fact(facts, "notes"),
            ArtworkPath = user.Artwork?.Primary ?? entry.ArtworkPath,
        };
    }

    private static string? IdentityKey(GameExternalIdentity? identity) =>
        identity is { Kind.Length: > 0, Value.Length: > 0 }
        && !string.IsNullOrWhiteSpace(identity.Kind)
        && !string.IsNullOrWhiteSpace(identity.Value)
            ? identity.Kind + "\u001f" + identity.Value
            : null;

    private static bool CoveredByIdentity(
        LibrarySnapshot snapshot,
        IReadOnlyDictionary<string, string> winnerByIdentity) =>
        IdentityKey(snapshot.Entry.ExternalIdentity) is { } key
        && winnerByIdentity.TryGetValue(key, out var canonical)
        && !canonical.Equals(snapshot.EntryId, StringComparison.Ordinal);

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
        target.Facts)
    {
        Activity = target.Activity,
    };

    private static string SourceOf(GameStatus status)
    {
        var declared = !string.IsNullOrWhiteSpace(status.Source)
            ? status.Source
            : Fact(status.Facts, "source");
        if (!string.IsNullOrWhiteSpace(declared))
            return NormalizeSource(declared);
        if (status.Id.StartsWith("library:", StringComparison.Ordinal))
            return GameCardSources.Local;
        if (!string.IsNullOrWhiteSpace(status.OwningStore))
            return GameCardSources.Store;
        return GameCardSources.Module;
    }

    private static string NormalizeSource(string value) => value.Trim().ToLowerInvariant();

    private static string KindOf(
        GameStatus status,
        string source,
        IReadOnlyDictionary<string, string> facts) =>
        !string.IsNullOrWhiteSpace(status.Kind)
            ? status.Kind
            : Fact(facts, "kind")
                ?? source switch
                {
                    GameCardSources.Local => "local",
                    GameCardSources.Store => "store",
                    GameCardSources.Recipe => "recipe",
                    _ => "module",
                };

    private static IReadOnlyList<string> CapabilitiesOf(GameCapabilities capabilities)
    {
        var values = new List<string>(8);
        if (capabilities.ContributesInstances) values.Add("instances");
        if (capabilities.UsesAccounts) values.Add("accounts");
        if (capabilities.HasMods) values.Add("mods");
        if (capabilities.ManagesInstall) values.Add("install");
        if (capabilities.CanLaunch) values.Add("launch");
        if (capabilities.SupervisesProcess) values.Add("supervised");
        if (capabilities.RequiresCurrentVersion) values.Add("current-version");
        var seenStores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in capabilities.ExternalStores)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var store = raw.Trim();
            if (seenStores.Add(store))
                values.Add("store:" + store);
        }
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
