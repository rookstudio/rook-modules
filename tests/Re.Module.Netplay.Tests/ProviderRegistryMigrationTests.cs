using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Re.Abi;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Netplay.Tests;

/// <summary>The migrated registries expose a handle per registration, owner-scoped withdrawal and
/// identity-checked removal, so a stale generation cannot withdraw the provider that replaced it.</summary>
public sealed class ProviderRegistryMigrationTests
{
    [Fact]
    public void NetplayRegistry_HandleOwnsExactlyOneAdapter()
    {
        var registry = new NetplayGameRegistry();
        var minecraft = new NetplayAdapter("minecraft");
        var handle = registry.RegisterWithOwner(minecraft, owner: "re.game.minecraft");

        handle.IsActive.Should().BeTrue();
        handle.Owner.Should().Be("re.game.minecraft");
        handle.Provider.Should().BeSameAs(minecraft);
        registry.Find("MINECRAFT").Should().BeSameAs(minecraft);

        handle.Dispose();

        handle.IsActive.Should().BeFalse();
        registry.Find("minecraft").Should().BeNull();
        registry.Games.Should().BeEmpty();
    }

    [Fact]
    public void NetplayRegistry_RejectsDuplicatesAndRecordsTheConflict()
    {
        var registry = new NetplayGameRegistry();
        registry.RegisterWithOwner(new NetplayAdapter("minecraft"), owner: "first");

        var act = () => registry.RegisterWithOwner(new NetplayAdapter("Minecraft"), owner: "second");

        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
        registry.Conflicts.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ProviderConflict<string>("Minecraft", "Reject", "first", "second"));
        registry.Find("minecraft").Should().NotBeNull();
    }

    [Fact]
    public void NetplayRegistry_RemoveOwnerWithdrawsOnlyItsAdapters()
    {
        var registry = new NetplayGameRegistry();
        registry.RegisterWithOwner(new NetplayAdapter("minecraft"), owner: "gen-1");
        registry.RegisterWithOwner(new NetplayAdapter("terraria"), owner: "gen-2");

        registry.RemoveOwner("gen-1").Should().Be(1);

        registry.Find("minecraft").Should().BeNull();
        registry.Find("terraria").Should().NotBeNull();
    }

    [Fact]
    public void NetplayRegistry_IdentityCheckedRemoveCannotWithdrawAReplacement()
    {
        var registry = new NetplayGameRegistry();
        var stale = new NetplayAdapter("minecraft");
        registry.RegisterWithOwner(stale);
        registry.Remove("minecraft");
        var live = new NetplayAdapter("Minecraft");
        registry.RegisterWithOwner(live, owner: "gen-2");

        registry.Remove("minecraft", stale).Should().BeFalse();
        registry.Find("minecraft").Should().BeSameAs(live);

        registry.Remove("minecraft", live).Should().BeTrue();
        registry.Find("minecraft").Should().BeNull();
    }

    [Fact]
    public void ServerBrowserRegistry_HandleDisposalAndOwnerRemovalWork()
    {
        var registry = new ServerBrowserRegistry();
        var second = new FakeBrowser("eco:second");
        var handle = registry.AddWithOwner(second, owner: "gen-1");
        registry.AddWithOwner(new FakeBrowser("eco:first"), owner: "gen-2");

        registry.List().Select(browser => browser.GameId)
            .Should().ContainInOrder("eco:first", "eco:second");
        registry.Find("eco:second").Should().BeSameAs(second);

        registry.Remove("eco:second", new FakeBrowser("eco:second")).Should().BeFalse();
        handle.Dispose();

        registry.List().Select(browser => browser.GameId).Should().Equal("eco:first");
        registry.RemoveOwner("gen-2").Should().Be(1);
        registry.List().Should().BeEmpty();
    }

    [Fact]
    public void ServerBrowserRegistry_RejectsDuplicatesAndRecordsTheConflict()
    {
        var registry = new ServerBrowserRegistry();
        registry.AddWithOwner(new FakeBrowser("eco:ss14"), owner: "first");

        var act = () => registry.AddWithOwner(new FakeBrowser("eco:ss14"), owner: "second");

        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
        registry.Conflicts.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ProviderConflict<string>("eco:ss14", "Reject", "first", "second"));
        registry.List().Should().ContainSingle();
    }

    [Fact]
    public async Task PartyRegistry_RemoveOwnerWithdrawsBothProviderSets()
    {
        var registry = new PartyInviteRegistry();
        registry.AddSourceWithOwner(new FixedSource("netplay", Invite("hosted")), owner: "gen-1");
        registry.AddJoinerWithOwner(new EchoJoiner("netplay"), owner: "gen-1");
        registry.AddJoinerWithOwner(new EchoJoiner("social"), owner: "gen-2");

        (await registry.CurrentAsync()).Should().NotBeNull();

        registry.RemoveOwner("gen-1").Should().Be(2);

        (await registry.CurrentAsync()).Should().BeNull();
        var joined = await registry.JoinAsync(
            "code", launch: false, instance: null, confirmed: true, new Context());
        joined.Succeeded.Should().BeTrue();
        joined.Fields.Should().ContainSingle(field => field.Value == "social");
    }

    [Fact]
    public async Task PartyRegistry_IdentityCheckedRemovalProtectsAReplacement()
    {
        var registry = new PartyInviteRegistry();
        var stale = new EchoJoiner("netplay");
        registry.AddJoinerWithOwner(stale);
        registry.RemoveJoiner("netplay");
        var live = new EchoJoiner("netplay");
        registry.AddJoinerWithOwner(live);

        registry.RemoveJoiner("netplay", stale).Should().BeFalse();

        var result = await registry.JoinAsync(
            "code", launch: false, instance: null, confirmed: true, new Context());
        result.Succeeded.Should().BeTrue();

        registry.RemoveJoiner("netplay", live).Should().BeTrue();
        var withdrawn = await registry.JoinAsync(
            "code", launch: false, instance: null, confirmed: true, new Context());
        withdrawn.Error?.Code.Should().Be("party.join-unavailable");
    }

    [Fact]
    public async Task PartyRegistry_SourcesKeepRegistrationOrderOnATie()
    {
        var registry = new PartyInviteRegistry();
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        registry.AddSource(new FixedSource("first", Invite("FIRST", expires)));
        registry.AddSource(new FixedSource("second", Invite("SECOND", expires)));

        (await registry.CurrentAsync())!.Code.Should().Be("FIRST");
    }

    [Fact]
    public void PartyRegistry_RejectsDuplicatesInEachSet()
    {
        var registry = new PartyInviteRegistry();
        registry.AddSource(new FixedSource("netplay", Invite("HOSTED")));
        registry.AddJoiner(new EchoJoiner("netplay"));

        var source = () => registry.AddSource(new FixedSource("netplay", Invite("OTHER")));
        var joiner = () => registry.AddJoiner(new EchoJoiner("netplay"));

        source.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
        joiner.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
        registry.SourceConflicts.Should().ContainSingle();
        registry.JoinerConflicts.Should().ContainSingle();
        registry.Conflicts.Should().HaveCount(2);
    }

    [Fact]
    public async Task PluginDeactivationReleasesItsRegistrationHandle()
    {
        var parties = new PartyInviteRegistry();
        var plugin = new NetplayProductPlugin(
            new StubOperations(), parties, sessions: null, TimeProvider.System);

        await plugin.ActivateAsync(null!, CancellationToken.None);
        var joined = await parties.JoinAsync(
            "code", launch: false, instance: null, confirmed: true, new Context());
        joined.Succeeded.Should().BeTrue();

        await plugin.DeactivateAsync(CancellationToken.None);
        var withdrawn = await parties.JoinAsync(
            "code", launch: false, instance: null, confirmed: true, new Context());
        withdrawn.Error?.Code.Should().Be("party.join-unavailable");
    }

    private static ActivePartyInvite Invite(string code, DateTimeOffset? expires = null) =>
        new("session", "game", code, expires ?? DateTimeOffset.UtcNow.AddHours(1));

    private sealed class NetplayAdapter(string gameId) : INetplayGame
    {
        public string GameId => gameId;

        public Task<NetplayHostEndpoint?> DiscoverHostAsync(CancellationToken ct) =>
            Task.FromResult<NetplayHostEndpoint?>(null);

        public Task<NetplayJoinResult> LaunchJoinAsync(
            string? instance,
            string host,
            int port,
            IExecutionContext context,
            CancellationToken ct) =>
            Task.FromResult(new NetplayJoinResult(false, "not a real game"));
    }

    private sealed class FakeBrowser(string gameId) : IServerBrowser
    {
        public string GameId => gameId;

        public Task<LauncherServerBrowserList> ListAsync(
            ServerBrowserQuery query,
            CancellationToken ct = default) =>
            Task.FromResult(new LauncherServerBrowserList([]));
    }

    private sealed class FixedSource(string sourceId, ActivePartyInvite invite)
        : IPartyInviteSource
    {
        public string SourceId => sourceId;

        public Task<ActivePartyInvite?> CurrentAsync(CancellationToken ct = default) =>
            Task.FromResult<ActivePartyInvite?>(invite);
    }

    private sealed class EchoJoiner(string sourceId) : IPartyJoinService
    {
        public string SourceId => sourceId;

        public Task<ProductCommandResult> JoinAsync(
            string code,
            bool launch,
            string? instance,
            bool confirmed,
            IExecutionContext context,
            CancellationToken ct = default) =>
            Task.FromResult(ProductCommandResult.Success("Joiner", sourceId));
    }

    private sealed class StubOperations : IPartyOperations
    {
        public Task<ProductCommandResult> ExecuteAsync(
            string operation,
            object input,
            IExecutionContext context,
            CancellationToken ct) =>
            Task.FromResult(ProductCommandResult.Success("Joined", operation));
    }

    private sealed class Context : IExecutionContext
    {
        public PluginId Caller => new("re.module.netplay.tests");

        public ILogger Log => NullLogger.Instance;

        public IJobs Jobs => null!;

        public IPrompt Prompt => null!;

        public IServiceProvider Services => null!;
    }
}
