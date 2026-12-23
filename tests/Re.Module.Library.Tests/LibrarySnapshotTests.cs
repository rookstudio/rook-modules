using FluentAssertions;
using Microsoft.Data.Sqlite;
using Re.Abi;
using Re.Application.Play;
using Re.Platform.Local;
using Re.Product;
using Re.Testing;
using Re.Vocab.Core;

namespace Re.Module.Library.Tests;

public sealed class LibrarySnapshotTests
{
    [Fact]
    public async Task AFailedRegistryReadKeepsTheLastKnownEntryAsStale()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new FlakyRegistry(new GameStatusRegistry());
        registry.Add(new StableGame("eco:test", "Test Game"));
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        var snapshots = new LibrarySnapshotRepository(store);

        var live = (await catalog.ListAsync(refresh: true)).Single();
        live.Stale.Should().BeFalse();
        live.Ready.Should().BeTrue();
        live.InstallState.Should().Be(LauncherGameInstallState.Installed);
        store.SnapshotWrites.Should().Be(1);

        var stored = await snapshots.GetAsync("eco:test");
        stored.Should().NotBeNull();
        stored!.CapturedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        // A steady projection is not rewritten on the next successful build.
        await catalog.ListAsync(refresh: true);
        store.SnapshotWrites.Should().Be(1);

        registry.Fail = true;
        var stale = (await catalog.ListAsync(refresh: true)).Single();
        stale.Stale.Should().BeTrue();
        stale.Ready.Should().BeFalse();
        stale.InstallState.Should().Be(LauncherGameInstallState.Unavailable);
        stale.InstallDetail.Should().NotBeNullOrWhiteSpace();
        stale.Summary.Should().Contain("last known state");
        stale.Next.Should().Be("rl library list");
        stale.Facts["stale"].Should().Be("true");
        stale.Facts.Should().ContainKey("stale.capturedAt");
        stale.Id.Should().Be("eco:test");
        stale.GameId.Should().Be("eco:test");
        stale.Name.Should().Be("Test Game");

        // A failed read never overwrites or purges the persisted snapshot.
        (await snapshots.GetAsync("eco:test"))!.CapturedAt.Should().Be(stored.CapturedAt);
        store.SnapshotWrites.Should().Be(1);
        store.DeletedSnapshots.Should().Be(0);

        registry.Fail = false;
        var restored = (await catalog.ListAsync(refresh: true)).Single();
        restored.Stale.Should().BeFalse();
        restored.Ready.Should().BeTrue();
        restored.Summary.Should().Be("Ready to play");
    }

    [Fact]
    public async Task StaleRowsStillReadTheCurrentOverlay()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new FlakyRegistry(new GameStatusRegistry());
        registry.Add(new StableGame("eco:test", "Test Game"));
        var overlay = new LibraryOverlayRepository(store);
        var catalog = new LibraryCatalog(registry, overlay, null, store);

        (await catalog.ListAsync(refresh: true)).Single().Favorite.Should().BeFalse();

        registry.Fail = true;
        await overlay.UpdateAsync(
            "eco:test",
            current => (current ?? new LibraryOverlayEntry("eco:test")) with
            {
                Favorite = true,
                Notes = "offline adjustment",
            });

        var stale = (await catalog.ListAsync(refresh: true)).Single();
        stale.Stale.Should().BeTrue();
        stale.Favorite.Should().BeTrue();
        stale.Notes.Should().Be("offline adjustment");

        await overlay.UpdateAsync(
            "eco:test",
            current => current! with
            {
                Favorite = false,
                Notes = null,
                Categories = null,
                Tags = null,
                SortName = null,
            });

        var cleared = (await catalog.ListAsync(refresh: true)).Single();
        cleared.Favorite.Should().BeFalse();
        cleared.Notes.Should().BeNull();
        cleared.Categories.Should().BeEmpty();
        cleared.Tags.Should().BeEmpty();
        cleared.SortName.Should().BeNull();
    }

    [Fact]
    public async Task ASecondCatalogCannotResetTheDurableMissingMark()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new GameStatusRegistry();
        registry.Add(new StableGame("eco:test", "Test Game"));
        var first = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        var second = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);

        (await first.ListAsync(refresh: true)).Single().Stale.Should().BeFalse();
        (await second.ListAsync(refresh: true)).Single().Stale.Should().BeFalse();

        registry.Remove("eco:test");
        (await first.ListAsync(refresh: true)).Single().Stale.Should().BeTrue();
        var marked = (await new LibrarySnapshotRepository(store).GetAsync("eco:test"))!;
        marked.MissingSince.Should().NotBeNull();

        (await second.ListAsync(refresh: true)).Single().Stale.Should().BeTrue();
        var after = (await new LibrarySnapshotRepository(store).GetAsync("eco:test"))!;
        after.MissingSince.Should().Be(marked.MissingSince);
    }

    [Fact]
    public async Task AFailedContributionInspectionDoesNotOverwriteTheSnapshot()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new GameStatusRegistry();
        var game = new StableGame("eco:test", "Test Game");
        registry.Add(game);
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        var snapshots = new LibrarySnapshotRepository(store);

        (await catalog.ListAsync(refresh: true)).Single().Ready.Should().BeTrue();
        var captured = (await snapshots.GetAsync("eco:test"))!.CapturedAt;

        game.Fail = true;
        var failed = (await catalog.ListAsync(refresh: true)).Single();
        failed.Stale.Should().BeFalse();
        failed.Ready.Should().BeFalse();
        (await snapshots.GetAsync("eco:test"))!.CapturedAt.Should().Be(captured);
        store.SnapshotWrites.Should().Be(1);
    }

    [Fact]
    public async Task ASuccessfulReadKeepsAMissingProviderEntryAsStale()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new GameStatusRegistry();
        var provider = new StableProvider(new StableGame("eco:test", "Test Game"));
        registry.AddProvider(provider);
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        var snapshots = new LibrarySnapshotRepository(store);

        (await catalog.ListAsync(refresh: true)).Single().Stale.Should().BeFalse();
        var stored = (await snapshots.GetAsync("eco:test"))!;
        stored.MissingSince.Should().BeNull();

        // The provider stays registered but reports nothing. GameStatusRegistry isolates the
        // outage and returns a successful short list, exactly like a genuinely removed game.
        provider.Games = [];
        var stale = (await catalog.ListAsync(refresh: true)).Single();
        stale.Stale.Should().BeTrue();
        stale.Ready.Should().BeFalse();
        stale.Name.Should().Be("Test Game");

        var missing = (await snapshots.GetAsync("eco:test"))!;
        missing.MissingSince.Should().NotBeNull();
        missing.CapturedAt.Should().Be(stored.CapturedAt);

        // A later read keeps the original missing mark rather than restarting the grace window.
        var markedAt = missing.MissingSince;
        (await catalog.ListAsync(refresh: true)).Single().Stale.Should().BeTrue();
        (await snapshots.GetAsync("eco:test"))!.MissingSince.Should().Be(markedAt);

        // The provider comes back: the live row wins and the missing mark is cleared.
        provider.Games = [new StableGame("eco:test", "Test Game")];
        var restored = (await catalog.ListAsync(refresh: true)).Single();
        restored.Stale.Should().BeFalse();
        restored.Ready.Should().BeTrue();
        (await snapshots.GetAsync("eco:test"))!.MissingSince.Should().BeNull();
    }

    [Fact]
    public async Task AMissingSnapshotExpiresAfterTheRetentionWindow()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new GameStatusRegistry();
        registry.Add(new StableGame("eco:test", "Test Game"));
        var first = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        (await first.ListAsync(refresh: true)).Single().Stale.Should().BeFalse();

        var snapshots = new LibrarySnapshotRepository(store);
        var stored = (await snapshots.GetAsync("eco:test"))!;
        await snapshots.WriteAsync(stored with
        {
            MissingSince = DateTimeOffset.UtcNow - LibraryCatalog.SnapshotRetention
                - TimeSpan.FromMinutes(1),
        });

        registry.Remove("eco:test");
        var second = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        (await second.ListAsync(refresh: true)).Should().BeEmpty();
        (await snapshots.GetAsync("eco:test")).Should().BeNull();
    }

    [Fact]
    public async Task NoSnapshotsAreWrittenWithoutALiveRegistryRead()
    {
        var absentStore = new CountingStore(new InMemoryStore());
        var absent = new LibraryCatalog(
            null, new LibraryOverlayRepository(absentStore), null, absentStore);
        (await absent.ListAsync(refresh: true)).Should().BeEmpty();
        absentStore.SnapshotWrites.Should().Be(0);
        (await new LibrarySnapshotRepository(absentStore).ListAsync()).Should().BeEmpty();

        var failingStore = new CountingStore(new InMemoryStore());
        var failing = new FlakyRegistry(new GameStatusRegistry()) { Fail = true };
        failing.Add(new StableGame("eco:test", "Test Game"));
        var failingCatalog = new LibraryCatalog(
            failing, new LibraryOverlayRepository(failingStore), null, failingStore);
        (await failingCatalog.ListAsync(refresh: true)).Should().BeEmpty();
        failingStore.SnapshotWrites.Should().Be(0);
        (await new LibrarySnapshotRepository(failingStore).ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ASnapshotSurvivesAProcessRestartThroughTheProductStore()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var database = Path.Combine(root, "product.db");
        Directory.CreateDirectory(root);
        try
        {
            var registry = new FlakyRegistry(new GameStatusRegistry());
            registry.Add(new StableGame("eco:test", "Test Game"));
            var firstStore = new SqliteAppStore(database);
            var first = new LibraryCatalog(
                registry, new LibraryOverlayRepository(firstStore), null, firstStore);
            (await first.ListAsync(refresh: true)).Single().Stale.Should().BeFalse();

            // A fresh store and catalog read the persisted JSON without ever seeing a live row.
            registry.Fail = true;
            var secondStore = new SqliteAppStore(database);
            var second = new LibraryCatalog(
                registry, new LibraryOverlayRepository(secondStore), null, secondStore);
            var stale = (await second.ListAsync(refresh: true)).Single();
            stale.Stale.Should().BeTrue();
            stale.Name.Should().Be("Test Game");
            stale.InstallState.Should().Be(LauncherGameInstallState.Unavailable);
            stale.Instances.Should().ContainSingle(instance => instance.Id == "main");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HealthyCardsSharingAnExternalIdentityMergeToTheCanonicalWinner()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new GameStatusRegistry();
        var identity = new GameExternalIdentity(
            "store-app", "105600");
        registry.Add(new IdentifiedGame("steam:105600", "Terraria", GameCardSources.Store)
        {
            OwningStore = "steam",
            Kind = "store",
            ExternalIdentity = identity,
            Next = "rl steam play 105600 --allow-launch",
        });
        registry.Add(new IdentifiedGame("eco:terraria", "Terraria", GameCardSources.Recipe)
        {
            Kind = "recipe",
            ExternalIdentity = identity,
            Next = "rl recipe play terraria",
        });
        registry.Add(new IdentifiedGame("eco:terraria-module", "Terraria", GameCardSources.Module)
        {
            Kind = "module",
            ExternalIdentity = identity,
            Next = "rl module play terraria",
        });
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);

        var entry = (await catalog.ListAsync(refresh: true)).Should().ContainSingle().Subject;

        entry.GameId.Should().Be("eco:terraria-module");
        entry.Source.Should().Be(GameCardSources.Module);
        entry.Kind.Should().Be("module");
        entry.Next.Should().Be("rl module play terraria");
        entry.ExternalIdentity.Should().Be(identity);
        (await catalog.FindAsync("steam:105600"))!.GameId.Should().Be("eco:terraria-module");
        (await catalog.FindAsync("eco:terraria"))!.GameId.Should().Be("eco:terraria-module");
        (await catalog.FindAsync("eco:terraria-module"))!.GameId.Should().Be("eco:terraria-module");
    }

    [Fact]
    public async Task SameSourceCardsTieBreakDeterministicallyByGameId()
    {
        var registry = new GameStatusRegistry();
        var identity = new GameExternalIdentity(
            "store-app", "294100");
        registry.Add(new IdentifiedGame("eco:b", "RimWorld", GameCardSources.Recipe)
        {
            ExternalIdentity = identity,
        });
        registry.Add(new IdentifiedGame("eco:a", "RimWorld", GameCardSources.Recipe)
        {
            ExternalIdentity = identity,
        });
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(new InMemoryStore()), null);

        var entry = (await catalog.ListAsync(refresh: true)).Should().ContainSingle().Subject;

        entry.GameId.Should().Be("eco:a");
        (await catalog.FindAsync("eco:b"))!.GameId.Should().Be("eco:a");
    }

    [Fact]
    public async Task SteamAppIdentityWithoutStoreRowUsesExternalArtworkAsFallback()
    {
        var registry = new GameStatusRegistry();
        var identity = new GameExternalIdentity("steam-app", "42");
        registry.Add(new IdentifiedGame("eco:external", "External", GameCardSources.Module)
        {
            Kind = "module",
            ExternalIdentity = identity,
        });
        var cover = new ImageRef(ImageRole.Emblem, "/steam/cover.jpg");
        var logo = new ImageRef(ImageRole.Emblem, "/steam/logo.png");
        var backdrop = new ImageRef(ImageRole.Generic, "/steam/hero.jpg");
        var catalog = new LibraryCatalog(
            registry,
            new LibraryOverlayRepository(new InMemoryStore()),
            null,
            externalArtwork: candidate =>
                candidate == identity
                    ? new LibraryExternalArtwork(
                        cover,
                        new GameBranding { Logo = logo, Backdrop = backdrop })
                    : null);

        var entry = (await catalog.ListAsync(refresh: true)).Should().ContainSingle().Subject;

        entry.SourceImage.Should().Be(cover);
        entry.SourceBranding!.Logo.Should().Be(logo);
        entry.SourceBranding.Backdrop.Should().Be(backdrop);
        entry.ArtworkPath.Should().Be(cover.Source);
    }

    [Fact]
    public async Task LegacyCardsWithoutAnExternalIdentityAreNotMerged()
    {
        var registry = new GameStatusRegistry();
        registry.Add(new StableGame("eco:a", "Same Name"));
        registry.Add(new StableGame("eco:b", "Same Name"));
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(new InMemoryStore()), null);

        (await catalog.ListAsync(refresh: true)).Select(entry => entry.GameId)
            .Should().BeEquivalentTo("eco:a", "eco:b");
        (await catalog.FindAsync("eco:a"))!.GameId.Should().Be("eco:a");
        (await catalog.FindAsync("eco:b"))!.GameId.Should().Be("eco:b");
    }

    [Fact]
    public async Task LosingAliasSnapshotIsDeletedAndNeverReappearsAsStale()
    {
        var store = new CountingStore(new InMemoryStore());
        var registry = new GameStatusRegistry();
        var identity = new GameExternalIdentity(
            "store-app", "105600");
        var steam = new IdentifiedGame("steam:105600", "Terraria", GameCardSources.Store)
        {
            OwningStore = "steam",
            Kind = "store",
            ExternalIdentity = identity,
        };
        var recipe = new IdentifiedGame("eco:terraria", "Terraria", GameCardSources.Recipe)
        {
            Kind = "recipe",
            ExternalIdentity = identity,
        };
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), null, store);
        var snapshots = new LibrarySnapshotRepository(store);

        registry.Add(steam);
        (await catalog.ListAsync(refresh: true)).Should().ContainSingle()
            .Which.GameId.Should().Be("steam:105600");
        (await snapshots.GetAsync("steam:105600")).Should().NotBeNull();

        registry.Add(recipe);
        var merged = await catalog.ListAsync(refresh: true);
        merged.Should().ContainSingle().Which.GameId.Should().Be("eco:terraria");
        (await snapshots.GetAsync("steam:105600")).Should().BeNull();
        store.DeletedSnapshots.Should().BeGreaterThan(0);

        registry.Remove("eco:terraria");
        registry.Remove("steam:105600");
        var stale = await catalog.ListAsync(refresh: true);
        stale.Should().ContainSingle().Which.GameId.Should().Be("eco:terraria");
        stale[0].Stale.Should().BeTrue();
    }

    [Fact]
    public async Task PlayStatsAreProjectedIntoInstancesAndTargetsWithOneRead()
    {
        var store = new InMemoryStore();
        var inner = new PlayStatsService(store);
        var startedAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var finished = await inner.BeginAsync(new PlaySessionStart(
            "eco:playable",
            "Playable",
            SessionId: "old",
            InstanceId: "main",
            InstanceName: "Main",
            Source: PlaySessionSources.Library,
            StartedAt: startedAt.AddHours(-1)));
        await inner.AttachProcessAsync(finished.SessionId, 1111, startedAt.AddHours(-1));
        await inner.FinishAsync(
            finished.SessionId,
            new PlaySessionFinish(
                PlaySessionStates.Exited,
                EndedAt: startedAt,
                Duration: TimeSpan.FromMinutes(30),
                ExitCode: 0,
                Started: true,
                Successful: true));
        var running = await inner.BeginAsync(new PlaySessionStart(
            "eco:playable",
            "Playable",
            SessionId: "now",
            InstanceId: "main",
            InstanceName: "Main",
            Source: PlaySessionSources.Library,
            StartedAt: startedAt));
        await inner.AttachProcessAsync(running.SessionId, 4242, startedAt);
        var stats = new CountingPlayStats(inner);
        var registry = new GameStatusRegistry();
        registry.Add(new PlayableGame("eco:playable", "Playable"));
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(store), stats);

        var entry = (await catalog.ListAsync(refresh: true)).Should().ContainSingle().Subject;

        stats.ListGamesCalls.Should().Be(1);
        stats.RunningCalls.Should().Be(0);
        var activity = entry.Instances.Should().ContainSingle().Subject.Activity;
        activity.Should().NotBeNull();
        activity!.Running.Should().BeTrue();
        activity.SessionId.Should().Be("now");
        activity.PlayedSeconds.Should().BeGreaterThanOrEqualTo(1800);
        var targetActivity = entry.Targets.Should().ContainSingle().Subject.Activity;
        targetActivity.Should().NotBeNull();
        targetActivity!.Running.Should().BeTrue();
        targetActivity.PlayedSeconds.Should().BeGreaterThanOrEqualTo(1800);
    }

    private sealed class IdentifiedGame(
        string id,
        string name,
        string source) : IGameStatus
    {
        public string Id { get; } = id;

        public string DisplayName { get; } = name;

        public string? Kind { get; init; }

        public string? OwningStore { get; init; }

        public GameExternalIdentity? ExternalIdentity { get; init; }

        public string? Next { get; init; }

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Task.FromResult(new GameStatus(
                Id,
                DisplayName,
                Ready: true,
                Summary: "Ready to play",
                Steps: [new ReadinessStep("Ready", true, null)],
                Next: Next)
            {
                Source = source,
                Kind = Kind,
                OwningStore = OwningStore,
                ExternalIdentity = ExternalIdentity,
                InstallState = LauncherGameInstallState.Installed,
                Capabilities = new GameCapabilities
                {
                    CanLaunch = true,
                    SupervisesProcess = source != GameCardSources.Store,
                    ExternalStores = OwningStore is { Length: > 0 } store ? [store] : [],
                },
                Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["source"] = source,
                    ["kind"] = Kind ?? source,
                },
            });
    }

    private sealed class PlayableGame(string id, string name) : IGameStatus
    {
        public string Id { get; } = id;

        public string DisplayName { get; } = name;

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Task.FromResult(new GameStatus(
                Id,
                DisplayName,
                Ready: true,
                Summary: "Ready to play",
                Steps: [],
                Next: "rl test play")
            {
                Instances =
                [
                    new LauncherInstanceView(
                        "main", "Main", Id, "1.0", Selected: true, Installed: true,
                        PendingInstall: false, AccountId: null),
                ],
                Targets =
                [
                    new GameTarget(
                        Id,
                        DisplayName,
                        "main",
                        "Main",
                        GameTargetKind.Instance,
                        GameTargetIsolation.Isolated,
                        Version: "1.0",
                        ContentCount: 0,
                        Active: true,
                        Installed: true),
                ],
                SelectedInstanceId = "main",
                Source = GameCardSources.Module,
                Kind = "module",
                Capabilities = new GameCapabilities
                {
                    CanLaunch = true,
                    SupervisesProcess = true,
                },
                InstallState = LauncherGameInstallState.Installed,
                Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["source"] = GameCardSources.Module,
                    ["kind"] = "module",
                },
            });
    }

    private sealed class CountingPlayStats(IPlayStats inner) : IPlayStats
    {
        public int ListGamesCalls { get; private set; }

        public int RunningCalls { get; private set; }

        public Task<PlaySession?> CurrentAsync(
            string? gameId = null, CancellationToken ct = default) =>
            inner.CurrentAsync(gameId, ct);

        public Task<IReadOnlyList<PlaySession>> RunningAsync(CancellationToken ct = default)
        {
            RunningCalls++;
            return inner.RunningAsync(ct);
        }

        public Task<PlaySession?> RunningForAsync(
            string gameId, string? instanceId = null, CancellationToken ct = default) =>
            inner.RunningForAsync(gameId, instanceId, ct);

        public Task<PlaySession?> GetSessionAsync(
            string sessionId, CancellationToken ct = default) =>
            inner.GetSessionAsync(sessionId, ct);

        public Task<PlaySessionList> SessionsAsync(
            PlaySessionQuery query, CancellationToken ct = default) =>
            inner.SessionsAsync(query, ct);

        public Task<GameStats?> GetGameAsync(string gameId, CancellationToken ct = default) =>
            inner.GetGameAsync(gameId, ct);

        public Task<IReadOnlyList<GameStats>> ListGamesAsync(CancellationToken ct = default)
        {
            ListGamesCalls++;
            return inner.ListGamesAsync(ct);
        }

        public Task<PlayStatsSummary> SummaryAsync(CancellationToken ct = default) =>
            inner.SummaryAsync(ct);

        public Task<int> ReconcileAsync(CancellationToken ct = default) =>
            inner.ReconcileAsync(ct);

        public Task ClearAsync(CancellationToken ct = default) => inner.ClearAsync(ct);
    }

    private sealed class StableGame(string id, string name) : IGameStatus
    {
        public bool Fail { get; set; }

        public string Id { get; } = id;

        public string DisplayName { get; } = name;

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Fail
                ? throw new InvalidOperationException("The game status source is offline.")
                : Task.FromResult(new GameStatus(
                    Id,
                    DisplayName,
                    Ready: true,
                    Summary: "Ready to play",
                    Steps: [new ReadinessStep("Ready", true, null)],
                    Next: "rl library play " + Id)
                {
                    Instances =
                    [
                        new LauncherInstanceView(
                            "main", "Main", Id, "1.0", Selected: true, Installed: true,
                            PendingInstall: false, AccountId: null),
                    ],
                    SelectedInstanceId = "main",
                    InstallState = LauncherGameInstallState.Installed,
                    Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["source"] = "module",
                        ["kind"] = "module",
                    },
                });
    }

    private sealed class StableProvider : IGameStatusProvider
    {
        public StableProvider(params IGameStatus[] games) => Games = games;

        public IReadOnlyList<IGameStatus> Games { get; set; }

        public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult(Games);
    }

    private sealed class FlakyRegistry(GameStatusRegistry inner) : IGameStatusRegistry
    {
        public bool Fail { get; set; }

        public long Revision => inner.Revision;

        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public void Add(IGameStatus game) => inner.Add(game);

        public void AddProvider(IGameStatusProvider provider) => inner.AddProvider(provider);

        public bool Remove(string gameId) => inner.Remove(gameId);

        public bool RemoveProvider(IGameStatusProvider provider) => inner.RemoveProvider(provider);

        public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default) =>
            Fail
                ? throw new InvalidOperationException("The game registry is offline.")
                : inner.ListAsync(ct);

        public IReadOnlyList<GameStatusConflict> ListConflicts() => inner.ListConflicts();

        public IReadOnlyCollection<string> StaticIds => inner.StaticIds;
    }

    private sealed class CountingStore(IStore inner) : IStore
    {
        public int SnapshotWrites { get; private set; }

        public int DeletedSnapshots { get; private set; }

        public Task<T?> GetAsync<T>(EntityRef entity, CancellationToken ct = default)
            where T : class =>
            inner.GetAsync<T>(entity, ct);

        public Task SetAsync<T>(EntityRef entity, T value, CancellationToken ct = default)
            where T : class
        {
            if (typeof(T) == typeof(LibrarySnapshot))
                SnapshotWrites++;
            return inner.SetAsync(entity, value, ct);
        }

        public Task<bool> DeleteAsync<T>(EntityRef entity, CancellationToken ct = default)
            where T : class
        {
            if (typeof(T) == typeof(LibrarySnapshot))
                DeletedSnapshots++;
            return inner.DeleteAsync<T>(entity, ct);
        }

        public IAsyncEnumerable<(EntityRef Entity, T Value)> QueryAsync<T>(
            CancellationToken ct = default)
            where T : class =>
            inner.QueryAsync<T>(ct);
    }
}
