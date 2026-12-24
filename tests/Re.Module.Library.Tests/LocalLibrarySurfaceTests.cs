using System.Text.RegularExpressions;
using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Local;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Testing;

namespace Re.Module.Library.Tests;

/// <summary>The local library exposes one private, unmounted exchange action for adding an
/// existing executable. It auto-generates valid unique ids, never overwrites an existing recipe,
/// never launches anything and refuses malformed action payloads.</summary>
public sealed class LocalLibrarySurfaceTests
{
    private static readonly Regex ValidId = new(
        "^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    [Fact]
    public async Task ProviderDeclaresOnlyTheWriteAddExchangeAndRegistersWithoutMounts()
    {
        var surfaces = new ModuleSurfaceRegistry();
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        services.Provide<IModuleSurfaceRegistry>(surfaces);
        services.Provide(new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)).WithSettings([]));
        await using var host = await ModuleTestHost.StartAsync(
            new LocalLibraryModule(),
            new ModuleTestHostOptions { Services = services });

        var provider = surfaces.Snapshot()
            .Should().ContainSingle(entry => entry.Provider is LocalLibrarySurfaceProvider)
            .Which.Provider;
        provider.Should().BeAssignableTo<ISurfaceExchangeProvider>();
        var exchange = (ISurfaceExchangeProvider)provider;
        exchange.Exchanges.Keys.Should().Equal(LocalLibrarySurfaceProvider.AddAction);
        exchange.Exchanges[LocalLibrarySurfaceProvider.AddAction]
            .Should().Equal(SurfaceFormEffects.Write);
        var surface = await provider.ReadAsync(CancellationToken.None);
        surface.Id.Should().Be(LocalLibrarySurfaceProvider.SurfaceId);
        surface.Mounts.Should().NotBeNull();
        surface.Mounts!.Should().BeEmpty();
    }

    [Fact]
    public async Task AddGeneratesValidUniqueIdsAndNeverOverwritesAnExistingRecipe()
    {
        var repository = new LibraryRecipeStore(new InMemoryStore());
        var provider = new LocalLibrarySurfaceProvider(repository);
        var firstExecutable = Path.Combine(
            Path.GetTempPath(), "rook-local-surface", "first", "run.sh");
        var secondExecutable = Path.Combine(
            Path.GetTempPath(), "rook-local-surface", "second", "run.sh");

        var first = await AddAsync(provider, "  My Game!  ", firstExecutable, "x");
        var second = await AddAsync(provider, "My Game", secondExecutable, null);

        first.Output.Should().Be("my-game");
        second.Output.Should().Be("my-game-2");
        ValidId.IsMatch(first.Output!).Should().BeTrue();
        ValidId.IsMatch(second.Output!).Should().BeTrue();
        var games = await repository.ListAsync();
        games.Should().HaveCount(2);
        var original = games.Single(game => game.Id == "my-game");
        original.Name.Should().Be("My Game!");
        original.DefaultProfile!.Executable.Should().Be(Path.GetFullPath(firstExecutable));
        original.DefaultProfile.Runner.Should().Be("x");
        original.DefaultProfile.RunnerKind.Should().Be(LibraryRunnerKinds.Custom);
        var added = games.Single(game => game.Id == "my-game-2");
        added.DefaultProfile!.Executable.Should().Be(Path.GetFullPath(secondExecutable));
        added.DefaultProfile.Runner.Should().Be(LibraryRunnerKinds.Native);
        added.DefaultProfile.RunnerKind.Should().Be(LibraryRunnerKinds.Native);
    }

    [Fact]
    public async Task AddUsesAFallbackIdForNamesWithoutAsciiSlugCharacters()
    {
        var repository = new LibraryRecipeStore(new InMemoryStore());
        var provider = new LocalLibrarySurfaceProvider(repository);

        var added = await AddAsync(provider, "  名字  ", "/opt/games/run.sh", null);

        added.Output.Should().Be("game");
        ValidId.IsMatch(added.Output!).Should().BeTrue();
        (await repository.GetAsync("game")).Should().NotBeNull();
    }

    [Fact]
    public async Task AddRefusesMalformedOptionsWithoutWriting()
    {
        var repository = new LibraryRecipeStore(new InMemoryStore());
        var provider = new LocalLibrarySurfaceProvider(repository);

        await FluentActions.Awaiting(() => provider.ExchangeAsync(new SurfaceExchangeRequest(
                LocalLibrarySurfaceProvider.SurfaceId,
                LocalLibrarySurfaceProvider.AddAction,
                Options: new Dictionary<string, string>(StringComparer.Ordinal))))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == LocalGameErrors.Invalid);
        await FluentActions.Awaiting(() => provider.ExchangeAsync(new SurfaceExchangeRequest(
                LocalLibrarySurfaceProvider.SurfaceId,
                LocalLibrarySurfaceProvider.AddAction,
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [LocalLibrarySurfaceProvider.NameOption] = "Game",
                })))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == LocalGameErrors.Invalid);
        await FluentActions.Awaiting(() => provider.ExchangeAsync(new SurfaceExchangeRequest(
                LocalLibrarySurfaceProvider.SurfaceId,
                LocalLibrarySurfaceProvider.AddAction,
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [LocalLibrarySurfaceProvider.NameOption] = "Game",
                    [LocalLibrarySurfaceProvider.ExecutableOption] = "/opt/games/run.sh",
                    ["unexpected"] = "value",
                })))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == LocalGameErrors.Invalid);
        await FluentActions.Awaiting(() => provider.ExchangeAsync(new SurfaceExchangeRequest(
                LocalLibrarySurfaceProvider.SurfaceId,
                LocalLibrarySurfaceProvider.AddAction,
                Input: "ignored",
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [LocalLibrarySurfaceProvider.NameOption] = "Game",
                    [LocalLibrarySurfaceProvider.ExecutableOption] = "/opt/games/run.sh",
                })))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == LocalGameErrors.Invalid);

        (await repository.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task SurfaceReadIsUnmountedAndEditIsNotACatalog()
    {
        var provider = new LocalLibrarySurfaceProvider(
            new LibraryRecipeStore(new InMemoryStore()));

        var surface = await provider.ReadAsync();

        surface.Id.Should().Be(LocalLibrarySurfaceProvider.SurfaceId);
        surface.Version.Should().Be(1);
        surface.Mounts.Should().NotBeNull();
        surface.Mounts!.Should().BeEmpty();
        surface.Sections.Should().BeEmpty();
        surface.Catalog.Should().BeNull();
        await FluentActions.Awaiting(() => provider.EditAsync(
                new SurfaceEdit(surface.Id, SurfaceEditKinds.SetFavorite)))
            .Should().ThrowAsync<NotSupportedException>();
    }

    private static Task<SurfaceExchangeResult> AddAsync(
        LocalLibrarySurfaceProvider provider,
        string name,
        string executable,
        string? runner)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LocalLibrarySurfaceProvider.NameOption] = name,
            [LocalLibrarySurfaceProvider.ExecutableOption] = executable,
        };
        if (runner is not null)
            options[LocalLibrarySurfaceProvider.RunnerOption] = runner;
        return provider.ExchangeAsync(new SurfaceExchangeRequest(
            LocalLibrarySurfaceProvider.SurfaceId,
            LocalLibrarySurfaceProvider.AddAction,
            Options: options));
    }
}
