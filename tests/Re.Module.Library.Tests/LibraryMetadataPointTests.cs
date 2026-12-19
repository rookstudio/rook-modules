using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Metadata;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Library.Tests;

/// <summary>The metadata module owns an ordered provider point. These tests compose the real
/// module through the host so the declared point and its contributions, not a test-only hook,
/// are what the chain sees.</summary>
public sealed class LibraryMetadataPointTests
{
    [Fact]
    public async Task ComposingTheModuleDeclaresBuiltInProvidersInPriorityOrder()
    {
        var services = new ModuleServices();
        services.Provide<ILibraryRecipeAuthority>(new StubRecipeAuthority());
        await using var host = await ModuleTestHost.StartAsync(
            new MetadataLibraryModule(),
            new ModuleTestHostOptions { Services = services });

        var point = host.Host.ExtensionPoint<ILibraryMetadataProvider>(
            LibraryExtensionPoints.Metadata);

        point.Status.Should().Be(ExtensionPointStatus.Ready);
        point.Contributions.Select(contribution => contribution.Value.Id)
            .Should().Equal("steam", "igdb", "steamgriddb");
        point.Contributions.Select(contribution => contribution.Meta.Priority)
            .Should().BeInDescendingOrder();
    }

    [Fact]
    public async Task AContributedProviderParticipatesInTheFetchChain()
    {
        var game = new LocalGame(
            "fixture-game",
            "Fixture Game",
            Metadata: new LocalGameMetadata(Source: "rook", SourceId: "local"));
        var authority = new StubRecipeAuthority { Game = game };
        var services = new ModuleServices();
        services.Provide<ILibraryRecipeAuthority>(authority);
        await using var host = await ModuleTestHost.StartAsync(
            new ILauncherModule[]
            {
                new MetadataLibraryModule(),
                new FixtureProviderModule(new FixtureMetadataProvider()),
            },
            new ModuleTestHostOptions { Services = services });

        var point = host.Host.ExtensionPoint<ILibraryMetadataProvider>(
            LibraryExtensionPoints.Metadata);
        point.Contributions.Select(contribution => contribution.Value.Id)
            .Should().Equal("fixture", "steam", "igdb", "steamgriddb");

        var run = await host.RunAsync(
            "--json", "library", "metadata", "fetch", "fixture-game",
            "--provider", "auto", "--yes");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        authority.SavedMetadata.Should().NotBeNull();
        authority.SavedMetadata!.Description.Should().Be("Fixture description");
    }

    private sealed class FixtureMetadataProvider : ILibraryMetadataProvider
    {
        public string Id => "fixture";

        public bool IsConfigured(IReadOnlyDictionary<string, string> settings) => true;

        public bool AppliesTo(LocalGame game) => true;

        public Task<LibraryMetadataProviderResult> FetchAsync(
            LibraryMetadataRequest request,
            CancellationToken ct = default) =>
            Task.FromResult(new LibraryMetadataProviderResult(
                new LibraryMetadataPatch(Description: "Fixture description"),
                Fields: ["description"]));
    }

    private sealed class FixtureProviderModule(ILibraryMetadataProvider provider) : ILauncherModule
    {
        public string Id => "library.metadata.fixture";

        public IReadOnlyList<ModuleCommandGroup> Groups => [];

        public void Configure(IModuleConfiguration builder) =>
            builder.AddPlugin(
                new PluginId("re.library.metadata.fixture"),
                new FixtureProviderPlugin(provider));
    }

    private sealed class FixtureProviderPlugin(ILibraryMetadataProvider provider) : IPlugin
    {
        public void Configure(IPluginBuilder builder) =>
            builder.Contribute<ILibraryMetadataProvider>(
                LibraryExtensionPoints.Metadata,
                provider,
                new ContributionMeta(1000));

        public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
            Task.CompletedTask;

        public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubRecipeAuthority : ILibraryRecipeAuthority
    {
        public LocalGame? Game { get; init; }

        public LibraryMetadataPatch? SavedMetadata { get; private set; }

        public Task<IReadOnlyList<LocalGame>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LocalGame>>(Game is null ? [] : [Game]);

        public Task<LocalGame?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(Game is not null && Game.Id == id ? Game : null);

        public Task<LibraryAddResult> AddAsync(LocalGame game, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<LocalGame?> UpdateMetadataAsync(
            string id,
            LibraryMetadataPatch patch,
            CancellationToken ct = default)
        {
            SavedMetadata = patch;
            return Task.FromResult<LocalGame?>(
                Game is not null && Game.Id == id ? Game : null);
        }

        public Task<LocalGame?> UpdateArtworkAsync(
            string id,
            LibraryArtworkPatch artwork,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);

        public Task<LocalGame?> UpdateProfileOverridesAsync(
            string id,
            string profileId,
            Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> update,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);
    }
}
