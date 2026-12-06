using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Re.Abi;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Platform;

namespace Re.Module.Netplay.Tests;

/// <summary>Session records are local capabilities with a small lifecycle; the daemon operation
/// is still the source of truth for whether a background session is alive.</summary>
public sealed class PartySessionTests
{
    [Fact]
    public void Store_WritesReadsListsAndRemovesASession()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef");

        store.Write(record);

        store.Read(record.SessionId).Should().BeEquivalentTo(record);
        store.List().Should().ContainSingle().Which.SessionId.Should().Be(record.SessionId);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(store.Root, record.SessionId + ".json"))
                .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        store.Remove(record.SessionId);
        store.Read(record.SessionId).Should().BeNull();
    }

    [Fact]
    public void Store_RejectsAnUnsafeSessionId()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);

        store.IsValidId("../escape").Should().BeFalse();
        store.IsValidId("short").Should().BeFalse();
    }

    [Fact]
    public async Task BackgroundHost_SubmitsTheDaemonAndPublishesTheInvite()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var daemon = new FakeDaemon
        {
            OnSubmit = (argv, operationId) =>
            {
                argv.Should().Contain("--background");
                argv.Should().Contain("--session-id");
                argv.Should().Contain(sessionId);
                operationId.Should().Be("party:" + sessionId);
                store.Write(Record(sessionId));
            },
        };
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565,
                Game: "fake",
                Background: true,
                SessionId: sessionId,
                Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Fields.Should().Contain(field => field.Label == "Code");
        daemon.Submitted.Should().Be(1);
        store.Read(sessionId).Should().NotBeNull();
    }

    [Fact]
    public async Task Leave_CancelsTheOperationAndRemovesTheRecord()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef");
        store.Write(record);
        var daemon = new FakeDaemon();
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon);

        var result = await operations.ExecuteAsync(
            "party.leave",
            new PartyLeaveInput(record.SessionId),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        daemon.Cancelled.Should().ContainSingle().Which.Should().Be(record.OperationId);
        store.Read(record.SessionId).Should().BeNull();
    }

    [Fact]
    public async Task Leave_ClearsAStaleRecordWhenTheDaemonNoLongerRunsIt()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef");
        store.Write(record);
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeDaemon { CancelResult = false });

        var result = await operations.ExecuteAsync(
            "party.leave",
            new PartyLeaveInput(record.SessionId),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Fields.Should().Contain(field => field.Label == "Cleared");
        store.Read(record.SessionId).Should().BeNull();
    }

    private static PartySessionRecord Record(string sessionId) => new(
        sessionId,
        "host",
        "party:" + sessionId,
        "fake",
        "RLPARTY1:test",
        null,
        25565,
        25566,
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow.AddHours(1),
        "running",
        null);

    private sealed class FakeDaemon : INetplayDaemon
    {
        public bool IsConfigured => true;
        public int Submitted { get; private set; }
        public List<string> Cancelled { get; } = [];
        public bool CancelResult { get; init; } = true;
        public Action<IReadOnlyList<string>, string>? OnSubmit { get; init; }

        public Task EnsureRunningAsync(CancellationToken ct) => Task.CompletedTask;

        public Task SubmitCommandAsync(
            IReadOnlyList<string> argv,
            string operationId,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Submitted++;
            OnSubmit?.Invoke(argv, operationId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, string>> StatusesAsync(
            IReadOnlyCollection<string> operationIds,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                operationIds.ToDictionary(id => id, _ => "running", StringComparer.Ordinal));

        public Task<bool> CancelAsync(string operationId, CancellationToken ct)
        {
            Cancelled.Add(operationId);
            return Task.FromResult(CancelResult);
        }
    }

    private sealed class ThrowingSidecar : IRookNetProcess
    {
        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort, int? udpPort, string token, TimeSpan lifetime, CancellationToken ct) =>
            throw new InvalidOperationException("background host must not start a sidecar");

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket, string token, ushort localPort, int? udpLocalPort,
            TimeSpan lifetime, CancellationToken ct) =>
            throw new InvalidOperationException("background join must not start a sidecar");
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
            Path.GetTempPath(), "rook-netplay-session-" + Guid.NewGuid().ToString("N"));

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

public sealed class PartyInviteTests
{
    [Fact]
    public void UdpInvite_RoundTripsWithBothPorts()
    {
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        var invite = new PartyInvite(
            Version: 2,
            SessionId: "0123456789abcdef",
            GameId: "coop",
            Port: 25565,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: expiry,
            UdpPort: 25566,
            Protocol: "tcp+udp");

        var code = PartyCodec.Encode(invite);
        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out var decoded, out var error)
            .Should().BeTrue(error);
        decoded.Should().BeEquivalentTo(invite);
    }

    [Fact]
    public void UdpInvite_RequiresAValidUdpPort()
    {
        var invite = new PartyInvite(
            Version: 2,
            SessionId: "0123456789abcdef",
            GameId: "coop",
            Port: 25565,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Protocol: "udp",
            UdpPort: null);

        PartyCodec.Validate(invite, DateTimeOffset.UtcNow, out var error).Should().BeFalse();
        error.Should().Contain("UDP port");
    }
}
