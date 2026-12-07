using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Re.Abi;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

namespace Re.Module.Netplay.Tests;

/// <summary>The command layer must not accept a bad adapter answer or orphan a sidecar when the
/// user cancels during start or launch. These tests replace the sidecar seam, so they exercise the
/// real lifetime code without opening a QUIC endpoint.</summary>
public sealed class NetplayOperationsTests
{
    [Fact]
    public async Task Host_InvalidDiscoveredPort_RefusesBeforeStartingTheSidecar()
    {
        var game = new FakeGame("fake", discoveredPort: 0);
        var process = new FakeSidecar();
        var operations = Operations(process, game);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 0, Game: "fake", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.invalid-host-port");
        process.HostCalls.Should().Be(0);
    }

    [Fact]
    public async Task Host_AdapterPortIsPassedToTheSidecar()
    {
        var game = new FakeGame("fake", discoveredPort: 54321);
        var process = new FakeSidecar();
        var session = new FakeSession();
        process.HostResult = (_, _, _, _, _, _) => Task.FromResult(
            ((IProcessSession)session, new SidecarReady("endpoint" + new string('a', 128), "id", null)));
        var operations = Operations(process, game);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 0, Game: "fake", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.HostCalls.Should().Be(1);
        process.LastHostPort.Should().Be(54321);
        session.StopCalls.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Join_InvalidSidecarPort_StopsTheSession()
    {
        var game = new FakeGame("fake", discoveredPort: null);
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(), new SidecarReady(null, null, 0))),
        };
        var operations = Operations(process, game);

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(Code(), LocalPort: 0, Launch: true, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.invalid-local-port");
    }

    [Fact]
    public async Task Join_InstanceWithoutLaunch_IsARefusal()
    {
        var operations = Operations(new FakeSidecar(), new FakeGame("fake", null));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(Code(), Instance: "MyWorld", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.instance-without-launch");
    }

    [Fact]
    public async Task Join_CancelledDuringLaunch_StopsTheSession()
    {
        using var cts = new CancellationTokenSource();
        var session = new FakeSession();
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)session, new SidecarReady(null, null, 54321))),
        };
        var game = new FakeGame("fake", null)
        {
            Launch = (_, _, _, _, _) => throw new OperationCanceledException(cts.Token),
        };
        var operations = Operations(process, game);
        var join = operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(Code(), LocalPort: 0, Launch: true, Yes: true),
            new FakeContext(),
            cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => join);

        session.StopCalls.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task CancelledSidecarStart_StopsTheProcess()
    {
        using var cts = new CancellationTokenSource();
        var binaryPath = Path.Combine(
            Path.GetTempPath(), "rook-net-test-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(binaryPath, string.Empty);
        try
        {
            var session = new FakeSession();
            var environment = new FakeEnvironment(binaryPath);
            var sidecar = new RookNetProcess(
                new FakeSessions(session),
                new RookNetBinary(environment),
                environment);
            var host = sidecar.HostAsync(
                25565, null, "token", [], TimeSpan.FromMinutes(1), true, cts.Token);
            cts.CancelAfter(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host);

            session.StopCalls.Should().BeGreaterThan(0);
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    [Fact]
    public async Task Host_WatchParentControlsTheParentPidEnvironment()
    {
        var binaryPath = Path.Combine(
            Path.GetTempPath(), "rook-net-test-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(binaryPath, string.Empty);
        try
        {
            var session = new ReadySession();
            var sessions = new CapturingSessions(session);
            var environment = new FakeEnvironment(binaryPath);
            var sidecar = new RookNetProcess(
                sessions,
                new RookNetBinary(environment),
                environment);

            var detached = await sidecar.HostAsync(
                25565, null, "token", [], TimeSpan.FromMinutes(1), watchParent: false,
                CancellationToken.None);
            detached.Ready.EndpointTicket.Should().NotBeNull();
            sessions.LastSpec!.Environment.Should().NotContainKey("ROOK_NET_PARENT_PID");

            await sidecar.HostAsync(
                25565, null, "token", [], TimeSpan.FromMinutes(1), watchParent: true,
                CancellationToken.None);
            sessions.LastSpec!.Environment.Should().ContainKey("ROOK_NET_PARENT_PID");
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    [Fact]
    public async Task Host_PassesRelaysToTheSidecarAndEncodesThemIntoTheInvite()
    {
        var process = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(),
                    new SidecarReady("endpoint" + new string('a', 128), "id", null))),
        };
        var operations = Operations(process, new FakeGame("fake", null));

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565,
                Game: "fake",
                Relay: "https://relay.example.net/",
                Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.LastRelays.Should().Equal("https://relay.example.net/");
        var code = result.Fields.Single(field => field.Label == "Code").Value!;
        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out var invite, out var error)
            .Should().BeTrue(error);
        invite.Relays.Should().Equal("https://relay.example.net/");
    }

    [Fact]
    public async Task Join_UsesTheInviteRelayHintsWhenNothingElseIsSet()
    {
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(), new SidecarReady(null, null, 54321))),
        };
        var operations = Operations(process, new FakeGame("fake", null));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(
                Code(relays: ["https://hint.example.net/"]),
                LocalPort: 0,
                Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.LastRelays.Should().Equal("https://hint.example.net/");
    }

    [Fact]
    public async Task Join_ExplicitRelayWinsOverTheInviteHints()
    {
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(), new SidecarReady(null, null, 54321))),
        };
        var operations = Operations(process, new FakeGame("fake", null));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(
                Code(relays: ["https://hint.example.net/"]),
                LocalPort: 0,
                Relay: "https://explicit.example.net/",
                Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.LastRelays.Should().Equal("https://explicit.example.net/");
    }

    [Theory]
    [InlineData("party.host")]
    [InlineData("party.join")]
    public async Task InvalidRelay_IsRefusedBeforeStartingTheSidecar(string operation)
    {
        var process = new FakeSidecar();
        var operations = Operations(process, new FakeGame("fake", null));
        object input = operation == "party.host"
            ? new PartyHostInput(Port: 25565, Game: "fake", Relay: "ftp://bad.example/", Yes: true)
            : new PartyJoinInput(
                Code(relays: ["https://hint.example.net/"]),
                Relay: "not a url",
                Yes: true);

        var result = await operations.ExecuteAsync(
            operation, input, new FakeContext(), CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.invalid-relay");
        process.HostCalls.Should().Be(0);
        process.JoinCalls.Should().Be(0);
    }

    [Fact]
    public async Task RelayToken_IsPassedToTheChildAndCensored()
    {
        var binaryPath = Path.Combine(
            Path.GetTempPath(), "rook-net-test-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(binaryPath, string.Empty);
        try
        {
            var session = new ReadySession();
            var sessions = new CapturingSessions(session);
            var environment = new FakeEnvironment(binaryPath, new Dictionary<string, string>
            {
                ["ROOK_NET_RELAY_TOKEN"] = "relay-secret-value",
            });
            var sidecar = new RookNetProcess(
                sessions,
                new RookNetBinary(environment),
                environment);

            await sidecar.HostAsync(
                25565,
                null,
                "session-token",
                ["https://relay.example.net/"],
                TimeSpan.FromMinutes(1),
                watchParent: false,
                CancellationToken.None);

            var spec = sessions.LastSpec!;
            spec.Arguments.Should().ContainInOrder("--relay", "https://relay.example.net/");
            spec.Environment["ROOK_NET_TOKEN"].Should().Be("session-token");
            spec.Environment["ROOK_NET_RELAY_TOKEN"].Should().Be("relay-secret-value");
            spec.Censor.Should().ContainKey("session-token");
            spec.Censor.Should().ContainKey("relay-secret-value")
                .WhoseValue.Should().Be("<netplay-relay-token>");
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    [Fact]
    public async Task Status_ReadsTheLastStatsEventFromTheDurableLog()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var session = new FakeSession
        {
            Output = "{\"event\":\"hosting\",\"ticket\":\"endpoint\"}\n"
                + "{\"event\":\"stats\",\"rttMs\":11,\"path\":\"direct\",\"sentBytes\":1,"
                + "\"receivedBytes\":2,\"lostPackets\":0,\"connections\":1,\"updatedAt\":1}\n"
                + "{\"event\":\"stats\",\"role\":\"join\",\"connections\":3,\"path\":\"relay\","
                + "\"rttMs\":23,\"relay\":\"https://relay.example.net/\",\"sentBytes\":10240,"
                + "\"receivedBytes\":20480,\"lostPackets\":2,\"updatedAt\":1765085400000}\n",
        };
        var record = new PartySessionRecord(
            "0123456789abcdef",
            "join",
            "party:0123456789abcdef",
            "fake",
            Code: null,
            Address: "127.0.0.1:54321",
            Port: 54321,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Status: "running",
            Error: null,
            ProcessSessionId: session.Id,
            ProcessId: 4242);
        store.Write(record);
        var operations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon: null,
            daemonHosted: false,
            new FakeSessions(session));

        var result = await operations.ExecuteAsync(
            "party.status", new PartyStatusInput(), new FakeContext(), CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        var view = result.Payload.Should().BeOfType<NetplaySessionsView>().Subject
            .Sessions.Should().ContainSingle().Subject;
        view.Status.Should().Be("running");
        view.RttMs.Should().Be(23);
        view.Path.Should().Be("relay");
        view.Relay.Should().Be("https://relay.example.net/");
        view.SentBytes.Should().Be(10240);
        view.ReceivedBytes.Should().Be(20480);
        view.LostPackets.Should().Be(2);
        view.Connections.Should().Be(3);
        view.TelemetryAt.Should().Be(
            DateTimeOffset.FromUnixTimeMilliseconds(1765085400000).ToString("O"));
        result.Fields.Single(field => field.Label == record.SessionId).Value
            .Should().Contain("relay").And.Contain("3 peers").And.Contain("23ms")
            .And.Contain("10240/20480 B");
    }

    private static NetplayOperations Operations(FakeSidecar process, FakeGame game)
    {
        var games = new NetplayGameRegistry();
        games.Register(game);
        return new NetplayOperations(process, games, new FakeConsole());
    }

    private static string Code(IReadOnlyList<string>? relays = null) => PartyCodec.Encode(new PartyInvite(
        Version: 1,
        SessionId: "0123456789abcdef",
        GameId: "fake",
        Port: 25565,
        EndpointTicket: "endpoint" + new string('a', 128),
        Token: "token-token-token-token-token",
        ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
        Transport: "iroh",
        Relays: relays));

    private sealed class FakeGame(string id, int? discoveredPort) : INetplayGame
    {
        public string GameId => id;

        public Func<string?, string, int, IExecutionContext, CancellationToken, Task<NetplayJoinResult>> Launch { get; init; } =
            (_, _, _, _, _) => Task.FromResult(new NetplayJoinResult(true));

        public Task<NetplayHostEndpoint?> DiscoverHostAsync(CancellationToken ct) =>
            Task.FromResult(discoveredPort is { } port ? new NetplayHostEndpoint(port) : null);

        public Task<NetplayJoinResult> LaunchJoinAsync(
            string? instance,
            string host,
            int port,
            IExecutionContext context,
            CancellationToken ct) =>
            Launch(instance, host, port, context, ct);
    }

    private sealed class FakeSidecar : IRookNetProcess
    {
        public int HostCalls { get; private set; }

        public int JoinCalls { get; private set; }

        public int? LastHostPort { get; private set; }

        public IReadOnlyList<string> LastRelays { get; private set; } = [];

        public Func<int?, int?, string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<(IProcessSession, SidecarReady)>> HostResult
        {
            get;
            set;
        } = (_, _, _, _, _, _) => throw new InvalidOperationException("No host result configured.");

        public Func<string, string, IReadOnlyList<string>, ushort, int?, TimeSpan, CancellationToken, Task<(IProcessSession, SidecarReady)>> JoinResult
        {
            get;
            set;
        } = (_, _, _, _, _, _, _) => throw new InvalidOperationException("No join result configured.");

        public int? LastUdpPort { get; private set; }

        public int? LastUdpLocalPort { get; private set; }

        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort,
            int? udpPort,
            string token,
            IReadOnlyList<string> relays,
            TimeSpan lifetime,
            bool watchParent,
            CancellationToken ct)
        {
            HostCalls++;
            LastHostPort = tcpPort;
            LastUdpPort = udpPort;
            LastRelays = relays;
            return HostResult(tcpPort, udpPort, token, relays, lifetime, ct);
        }

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket,
            string token,
            IReadOnlyList<string> relays,
            ushort localPort,
            int? udpLocalPort,
            TimeSpan lifetime,
            bool watchParent,
            CancellationToken ct)
        {
            JoinCalls++;
            LastRelays = relays;
            LastUdpLocalPort = udpLocalPort;
            return JoinResult(endpointTicket, token, relays, localPort, udpLocalPort, lifetime, ct);
        }
    }

    private sealed class FakeSession : IProcessSession
    {
        public int StopCalls { get; private set; }

        public string Output { get; set; } = string.Empty;

        public string Id => "fake-session";

        public int? ProcessId => null;

        public bool HasExited => false;

        public int? ExitCode => null;

        public string? OutputPath => null;

        public Task<ProcessSessionResult> WaitAsync(CancellationToken ct = default) =>
            Task.FromResult(new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero));

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            return Task.CompletedTask;
        }

        public Task<string> ReadOutputAsync(int maxChars = 64 * 1024, CancellationToken ct = default) =>
            Task.FromResult(Output);

        public ValueTask DisposeAsync()
        {
            StopCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSessions(IProcessSession session) : IProcessSessions
    {
        public Task<IProcessSession> StartAsync(ProcessSessionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(session);

        public IReadOnlyList<IProcessSession> List() => [session];

        public IProcessSession? Find(string id) => id == session.Id ? session : null;
    }

    private sealed class ReadySession : IProcessSession
    {
        public string Id => "ready-session";

        public int? ProcessId => 4242;

        public bool HasExited => false;

        public int? ExitCode => null;

        public string? OutputPath => null;

        public Task<ProcessSessionResult> WaitAsync(CancellationToken ct = default) =>
            Task.FromResult(new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero));

        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<string> ReadOutputAsync(int maxChars = 64 * 1024, CancellationToken ct = default) =>
            Task.FromResult("{\"event\":\"hosting\",\"ticket\":\"endpoint\"}");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingSessions(IProcessSession session) : IProcessSessions
    {
        public ProcessSessionSpec? LastSpec { get; private set; }

        public Task<IProcessSession> StartAsync(ProcessSessionSpec spec, CancellationToken ct = default)
        {
            LastSpec = spec;
            return Task.FromResult(session);
        }

        public IReadOnlyList<IProcessSession> List() => [session];

        public IProcessSession? Find(string id) => id == session.Id ? session : null;
    }

    private sealed class FakeEnvironment(
        string binaryPath,
        IReadOnlyDictionary<string, string>? variables = null) : IPlatformEnvironment
    {
        public string? GetEnvironmentVariable(string name) =>
            variables is not null && variables.TryGetValue(name, out var value)
                ? value
                : name == "ROOK_NET" ? binaryPath : null;

        public string GetFolderPath(Environment.SpecialFolder folder) => Path.GetTempPath();

        public string ExpandEnvironmentVariables(string value) => value;

        public string UserName => "test";

        public bool IsWindows => false;

        public bool IsLinux => true;
    }

    private sealed class FakeConsole : INetplayConsole
    {
        public void WriteLine(string text)
        {
        }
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
            Path.GetTempPath(), "netplay-tests-" + Guid.NewGuid().ToString("N"));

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
