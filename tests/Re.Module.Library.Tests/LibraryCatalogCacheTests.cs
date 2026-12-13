using FluentAssertions;
using Re.Product;
using Re.Testing;
using Re.Vocab.Core;

namespace Re.Module.Library.Tests;

public sealed class LibraryCatalogCacheTests
{
    [Fact]
    public async Task ARegistrationChangeIsVisibleOnTheNextReadWithoutWaitingForTheTtl()
    {
        var registry = new GameStatusRegistry();
        registry.Add(new TestGame("eco:first", "First Game"));
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(new InMemoryStore()), null);

        // Fill the short cache through the ordinary read path.
        var filled = await catalog.ListAsync(refresh: false);
        filled.Select(entry => entry.GameId).Should().Equal("eco:first");

        registry.Add(new TestGame("eco:second", "Second Game"));
        var afterGame = await catalog.ListAsync(refresh: false);
        afterGame.Select(entry => entry.GameId).Should().Equal("eco:first", "eco:second");

        registry.AddProvider(new StaticProvider(new TestGame("eco:third", "Third Game")));
        var afterProvider = await catalog.ListAsync(refresh: false);
        afterProvider.Select(entry => entry.GameId).Should()
            .Equal("eco:first", "eco:second", "eco:third");
    }

    [Fact]
    public async Task ReadsWithAnUnchangedRevisionReuseTheCachedSnapshot()
    {
        var registry = new GameStatusRegistry();
        registry.Add(new TestGame("eco:static", "Static Game"));
        var provider = new CountingProvider(new TestGame("eco:test", "Test Game"));
        registry.AddProvider(provider);
        var catalog = new LibraryCatalog(
            registry, new LibraryOverlayRepository(new InMemoryStore()), null);

        var first = await catalog.ListAsync(refresh: false);
        provider.Reads.Should().Be(1);

        var second = await catalog.ListAsync(refresh: false);
        second.Should().BeSameAs(first);
        provider.Reads.Should().Be(1);

        // A duplicate static registration keeps the first contribution and does not bump the
        // revision, so the snapshot stays valid.
        registry.Add(new TestGame("eco:static", "Static Game"));
        var third = await catalog.ListAsync(refresh: false);
        third.Should().BeSameAs(first);
        provider.Reads.Should().Be(1);

        // Adding a provider bumps the revision, so the next read rebuilds, but a source that
        // contributes nothing leaves the rows unchanged.
        registry.AddProvider(new StaticProvider());
        var rebuilt = await catalog.ListAsync(refresh: false);
        rebuilt.Select(entry => entry.GameId).Should()
            .Equal(first.Select(entry => entry.GameId));
        provider.Reads.Should().Be(2);
    }

    [Fact]
    public async Task AHostWithoutARegistryStillServesACachedSnapshot()
    {
        var catalog = new LibraryCatalog(
            null, new LibraryOverlayRepository(new InMemoryStore()), null);

        var first = await catalog.ListAsync(refresh: false);
        first.Should().BeEmpty();

        var second = await catalog.ListAsync(refresh: false);
        second.Should().BeSameAs(first);
    }

    [Fact]
    public async Task LimitedLibraryKeepsTheIdAndDoesNotCountStaleRowsAsReady()
    {
        var registry = new GameStatusRegistry();
        registry.Add(new TestGame("eco:one", "First"));
        var catalog = new LibraryCatalog(registry, new LibraryOverlayRepository(new InMemoryStore()), null);
        var entry = (await catalog.ListAsync(refresh: false)).Single() with { Stale = true, Ready = true };
        var view = LibraryPresentation.EntryListView([entry], 3, 5);
        var table = view.Sections.OfType<TableSection>().Single();
        table.Title.Should().Contain("1 of 3").And.Contain("0 ready");
        table.Rows.Single().Select(cell => cell.Text).Should().Contain(entry.Id).And.Contain("stale");
        view.Sections.OfType<CardsSection>().Single().Cards.Single().Fields
            .Should().Contain(field => field.Value.Text == "rl library list --refresh");
    }

    private sealed class TestGame(string id, string name) : IGameStatus
    {
        public string Id { get; } = id;

        public string DisplayName { get; } = name;

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Task.FromResult(new GameStatus(
                Id,
                DisplayName,
                Ready: true,
                Summary: "Ready to play",
                Steps: []));
    }

    private sealed class StaticProvider(params IGameStatus[] games) : IGameStatusProvider
    {
        public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IGameStatus>>(games);
    }

    private sealed class CountingProvider(params IGameStatus[] games) : IGameStatusProvider
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<IGameStatus>> ListAsync(CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<IGameStatus>>(games);
        }
    }
}
