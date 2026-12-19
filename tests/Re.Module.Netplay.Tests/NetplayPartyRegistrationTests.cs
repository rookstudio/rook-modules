using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Re.Abi;
using Re.Accounts;
using Re.Application.Doctor;
using Re.Application.Operations;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform;
using Re.Product;
using Re.Product.Sharing;

namespace Re.Module.Netplay.Tests;

/// <summary>Party providers are live contributions: registering the module must leave the shared
/// registry untouched, and only an active plugin may own the netplay source and joiner.</summary>
public sealed class NetplayPartyRegistrationTests
{
    [Fact]
    public async Task Activation_RegistersPartyProviders_AndDeactivationWithdrawsThem()
    {
        using var paths = new TempPaths();
        var clock = new TestTimeProvider();
        var services = new ModuleServices();
        services.Provide<IPlatformPaths>(paths);
        services.Provide<TimeProvider>(clock);
        services.Provide(new PartyInviteRegistry(clock));
        await using var host = await ModuleTestHost.StartAsync(
            new NetplayModule(),
            new ModuleTestHostOptions { Services = services });
        var parties = host.Services.Require<PartyInviteRegistry>();
        new PartySessionStore(paths).Write(HostRecord(clock));

        var invite = await parties.CurrentAsync();
        invite.Should().NotBeNull("activation registers the netplay invite source");
        invite!.Code.Should().Be("RLPARTY1:test");

        var join = await parties.JoinAsync(
            "not-a-party-code", launch: false, instance: null, confirmed: true, new FakeContext());
        join.Error?.Code.Should().Be("netplay.invalid-invite", "activation registers the joiner");

        await host.Host.DeactivateAsync();

        (await parties.CurrentAsync()).Should().BeNull("deactivation withdraws the invite source");
        var withdrawn = await parties.JoinAsync(
            "not-a-party-code", launch: false, instance: null, confirmed: true, new FakeContext());
        withdrawn.Succeeded.Should().BeFalse();
        withdrawn.Error?.Code.Should().Be("party.join-unavailable", "deactivation withdraws the joiner");
    }

    [Fact]
    public async Task Activation_InviteSourceChecksTheDurableProcessSession()
    {
        using var paths = new TempPaths();
        var clock = new TestTimeProvider();
        var services = new ModuleServices();
        services.Provide<IPlatformPaths>(paths);
        services.Provide<TimeProvider>(clock);
        services.Provide(new PartyInviteRegistry(clock));
        services.Provide<IProcessSessions>(new NoProcessSessions());
        await using var host = await ModuleTestHost.StartAsync(
            new NetplayModule(),
            new ModuleTestHostOptions { Services = services });
        var parties = host.Services.Require<PartyInviteRegistry>();
        new PartySessionStore(paths).Write(
            HostRecord(clock) with { ProcessSessionId = "dead-sidecar" });

        (await parties.CurrentAsync()).Should().BeNull(
            "the module wires IProcessSessions into the invite source");
    }

    [Fact]
    public async Task Reactivation_ReplacesAStaleProviderWithTheSameId()
    {
        using var paths = new TempPaths();
        var services = new ModuleServices();
        services.Provide<IPlatformPaths>(paths);
        await using var host = await ModuleTestHost.StartAsync(
            new NetplayModule(),
            new ModuleTestHostOptions { Services = services });
        var parties = host.Services.Require<PartyInviteRegistry>();

        await host.Host.DeactivateAsync();
        parties.AddJoiner(new StaleJoiner());

        await host.Host.BuildAsync();

        var join = await parties.JoinAsync(
            "not-a-party-code", launch: false, instance: null, confirmed: true, new FakeContext());
        join.Error?.Code.Should().Be(
            "netplay.invalid-invite",
            "re-activation must replace the stale netplay joiner instead of failing on its id");
    }

    [Fact]
    public async Task Register_DoesNotMutateTheLivePartyRegistry()
    {
        var services = new ModuleServices();
        var parties = new PartyInviteRegistry();
        services.Provide(parties);
        services.Provide<IPlatformEnvironment>(new TestPlatformEnvironment());
        services.Provide<IProcessSessions>(new NoProcessSessions());
        var builder = new RecordingModuleBuilder(services);

        new NetplayModule().Configure(builder);

        builder.Plugins.Should().ContainSingle(plugin => plugin.Id == NetplayProductPlugin.Id);
        (await parties.CurrentAsync()).Should().BeNull("registration never adds an invite source");
        var join = await parties.JoinAsync(
            "not-a-party-code", launch: false, instance: null, confirmed: true, new FakeContext());
        join.Error?.Code.Should().Be(
            "party.join-unavailable", "registration never adds a joiner");
    }

    private static PartySessionRecord HostRecord(TimeProvider time)
    {
        var now = time.GetUtcNow();
        return new PartySessionRecord(
            SessionId: "0123456789abcdef",
            Role: "host",
            OperationId: "party:0123456789abcdef",
            GameId: "fake",
            Code: "RLPARTY1:test",
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: now,
            ExpiresAt: now.AddHours(1),
            Status: "running",
            Error: null);
    }

    private sealed class RecordingModuleBuilder(ModuleServices services) : IModuleConfiguration
    {
        public ModuleServices Services { get; } = services;

        public List<(PluginId Id, IPlugin Plugin)> Plugins { get; } = [];

        public void AddGame(IGameStatus game)
        {
        }

        public void AddAccountProvider(IAccountProvider provider)
        {
        }

        public void AddShareGame(IShareGame game)
        {
        }

        public void AddContentSortProvider(IContentSortProvider provider)
        {
        }

        public void AddPlugin(PluginId id, IPlugin plugin) => Plugins.Add((id, plugin));

        public void AddDoctorProbe(IDoctorProbe probe)
        {
        }

        public void AddDaemonHandler(
            string kind,
            Func<DaemonRequest, CancellationToken, Task<SubmitResolution>> handler)
        {
        }
    }

    private sealed class NoProcessSessions : IProcessSessions
    {
        public Task<IProcessSession> StartAsync(
            ProcessSessionSpec spec, CancellationToken ct = default) =>
            throw new NotSupportedException("Registration never starts a process.");

        public IReadOnlyList<IProcessSession> List() => [];

        public IProcessSession? Find(string id) => null;
    }

    private sealed class StaleJoiner : IPartyJoinService
    {
        public string SourceId => "netplay";

        public Task<ProductCommandResult> JoinAsync(
            string code,
            bool launch,
            string? instance,
            bool confirmed,
            IExecutionContext context,
            CancellationToken ct = default) =>
            Task.FromResult(ProductCommandResult.Refusal(
                "party.stale-joiner", "This joiner was left by an earlier composition."));
    }

    private sealed class FakeContext : IExecutionContext
    {
        public PluginId Caller => new("test");

        public ILogger Log => NullLogger.Instance;

        public IJobs Jobs => null!;

        public IPrompt Prompt => null!;

        public IServiceProvider Services => null!;
    }

    private sealed class TempPaths : IPlatformPaths, IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "rook-netplay-module-" + Guid.NewGuid().ToString("N"));

        public string Home => _root;

        public string DataHome => Path.Combine(_root, "data");

        public string ConfigHome => Path.Combine(_root, "config");

        public string CacheHome => Path.Combine(_root, "cache");

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}
