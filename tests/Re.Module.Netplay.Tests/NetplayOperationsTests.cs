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
        process.HostResult = (_, _, _, _, _) => Task.FromResult(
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
            JoinResult = (_, _, _, _, _, _) => Task.FromResult(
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
            JoinResult = (_, _, _, _, _, _) => Task.FromResult(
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
            var sidecar = new RookNetProcess(
                new FakeSessions(session),
                new RookNetBinary(new FakeEnvironment(binaryPath)));
            var host = sidecar.HostAsync(25565, null, "token", TimeSpan.FromMinutes(1), true, cts.Token);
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
            var sidecar = new RookNetProcess(
                sessions,
                new RookNetBinary(new FakeEnvironment(binaryPath)));

            var detached = await sidecar.HostAsync(
                25565, null, "token", TimeSpan.FromMinutes(1), watchParent: false,
                CancellationToken.None);
            detached.Ready.EndpointTicket.Should().NotBeNull();
            sessions.LastSpec!.Environment.Should().NotContainKey("ROOK_NET_PARENT_PID");

            await sidecar.HostAsync(
                25565, null, "token", TimeSpan.FromMinutes(1), watchParent: true,
                CancellationToken.None);
            sessions.LastSpec!.Environment.Should().ContainKey("ROOK_NET_PARENT_PID");
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    private static NetplayOperations Operations(FakeSidecar process, FakeGame game)
    {
        var games = new NetplayGameRegistry();
        games.Register(game);
        return new NetplayOperations(process, games, new FakeConsole());
    }

    private static string Code() => PartyCodec.Encode(new PartyInvite(
        Version: 1,
        SessionId: "0123456789abcdef",
        GameId: "fake",
        Port: 25565,
        EndpointTicket: "endpoint" + new string('a', 128),
        Token: "token-token-token-token-token",
        ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
        Transport: "iroh"));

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

        public int? LastHostPort { get; private set; }

        public Func<int?, int?, string, TimeSpan, CancellationToken, Task<(IProcessSession, SidecarReady)>> HostResult
        {
            get;
            set;
        } = (_, _, _, _, _) => throw new InvalidOperationException("No host result configured.");

        public Func<string, string, ushort, int?, TimeSpan, CancellationToken, Task<(IProcessSession, SidecarReady)>> JoinResult
        {
            get;
            set;
        } = (_, _, _, _, _, _) => throw new InvalidOperationException("No join result configured.");

        public int? LastUdpPort { get; private set; }

        public int? LastUdpLocalPort { get; private set; }

        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort,
            int? udpPort,
            string token,
            TimeSpan lifetime,
            bool watchParent,
            CancellationToken ct)
        {
            HostCalls++;
            LastHostPort = tcpPort;
            LastUdpPort = udpPort;
            return HostResult(tcpPort, udpPort, token, lifetime, ct);
        }

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket,
            string token,
            ushort localPort,
            int? udpLocalPort,
            TimeSpan lifetime,
            bool watchParent,
            CancellationToken ct)
        {
            LastUdpLocalPort = udpLocalPort;
            return JoinResult(endpointTicket, token, localPort, udpLocalPort, lifetime, ct);
        }
    }

    private sealed class FakeSession : IProcessSession
    {
        public int StopCalls { get; private set; }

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
            Task.FromResult(string.Empty);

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

    private sealed class FakeEnvironment(string binaryPath) : IPlatformEnvironment
    {
        public string? GetEnvironmentVariable(string name) => name == "ROOK_NET" ? binaryPath : null;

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
}
