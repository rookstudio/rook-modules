using System.Globalization;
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
    string? Notes = null);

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
/// <see cref="LibraryOverlayRepository"/>, and returns the same rows every surface can render.</summary>
internal sealed class LibraryCatalog(
    IGameStatusRegistry? registry,
    LibraryOverlayRepository overlay,
    IPlayStats? playStats)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, long Version, IReadOnlyList<LibraryEntryView> Entries)? _cache;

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

            var version = await overlay.GetVersionAsync(ct).ConfigureAwait(false);
            var entries = await BuildAsync(ct).ConfigureAwait(false);
            _cache = (DateTimeOffset.UtcNow, version, entries);
            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> CacheValidAsync(
        (DateTimeOffset At, long Version, IReadOnlyList<LibraryEntryView> Entries) cache,
        CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - cache.At >= CacheLifetime)
            return false;
        return cache.Version == await overlay.GetVersionAsync(ct).ConfigureAwait(false);
    }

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
        var overlays = await overlay.ListAsync(ct).ConfigureAwait(false);
        var stats = await ReadStatsAsync(ct).ConfigureAwait(false);

        var entries = await Task.WhenAll(statuses.Select(status =>
            ProjectAsync(status, overlays, stats, ct))).ConfigureAwait(false);
        return entries
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<IReadOnlyList<IGameStatus>> ReadStatusesAsync(CancellationToken ct)
    {
        return registry is null
            ? []
            : await registry.ListAsync(ct).ConfigureAwait(false);
    }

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

    private static async Task<LibraryEntryView> ProjectAsync(
        IGameStatus contribution,
        IReadOnlyDictionary<string, LibraryOverlayEntry> overlays,
        IReadOnlyDictionary<string, GameStats> stats,
        CancellationToken ct)
    {
        GameStatus status;
        try
        {
            status = await contribution.InspectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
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
        return new LibraryEntryView(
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
            user?.Notes ?? Fact(facts, "notes"));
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
