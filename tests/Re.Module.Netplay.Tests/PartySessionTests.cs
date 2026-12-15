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
    public void Store_ReplacesASessionFileSymlinkWithoutTouchingItsTarget()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef");
        Directory.CreateDirectory(store.Root);
        var outside = Path.Combine(paths.Home, "outside.json");
        File.WriteAllText(outside, "sentinel");
        var path = Path.Combine(store.Root, record.SessionId + ".json");
        File.CreateSymbolicLink(path, outside);

        store.Write(record);

        File.ReadAllText(outside).Should().Be("sentinel");
        new FileInfo(path).LinkTarget.Should().BeNull();
        store.Read(record.SessionId).Should().BeEquivalentTo(record);
    }

    [Fact]
    public void Store_RefusesALinkedSessionsDirectoryAndWritesNothingOutside()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var parent = Path.GetDirectoryName(store.Root)!;
        Directory.CreateDirectory(parent);
        var outside = Path.Combine(paths.Home, "outside-sessions");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(store.Root, outside);

        var act = () => store.Write(Record("0123456789abcdef"));

        act.Should().Throw<Re.GameKit.PathSafetyException>();
        Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
    }

    [Fact]
    public void Store_RemoveDoesNotFollowALinkedSessionsDirectory()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var parent = Path.GetDirectoryName(store.Root)!;
        Directory.CreateDirectory(parent);
        var outside = Path.Combine(paths.Home, "outside-sessions");
        Directory.CreateDirectory(outside);
        var record = Path.Combine(outside, sessionId + ".json");
        File.WriteAllText(record, "{}");
        Directory.CreateSymbolicLink(store.Root, outside);

        store.Remove(sessionId);

        File.Exists(record).Should().BeTrue();
    }

    [Fact]
    public async Task InviteSource_PublishesOnlyAnUnexpiredRunningHostCode()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var source = new NetplayPartyInviteSource(store, TimeProvider.System);
        var host = Record("0123456789abcdef");
        store.Write(host);
        store.Write(Record("fedcba9876543210") with
        {
            Role = "join",
            Code = null,
        });
        store.Write(Record("aaaaaaaaaaaaaaaa") with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });

        var current = await source.CurrentAsync();

        current.Should().NotBeNull();
        current!.SessionId.Should().Be(host.SessionId);
        current.GameId.Should().Be("fake");
        current.Code.Should().Be("RLPARTY1:test");
        store.Remove(host.SessionId);
        (await source.CurrentAsync()).Should().BeNull();
    }

    [Fact]
    public async Task InviteSource_StopsPublishingWhenTheSidecarProcessIsDead()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var process = new FakeSession(4242) { HasExited = false };
        var source = new NetplayPartyInviteSource(
            store, TimeProvider.System, new FakeProcesses(process));
        var host = Record("0123456789abcdef") with { ProcessSessionId = process.Id };
        store.Write(host);

        (await source.CurrentAsync()).Should().NotBeNull();

        process.HasExited = true;

        (await source.CurrentAsync()).Should().BeNull(
            "a dead sidecar stops publishing the durable host invite");
    }

    [Fact]
    public async Task InviteSource_StopsPublishingWhenTheRecordedProcessSessionIsMissing()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var source = new NetplayPartyInviteSource(
            store, TimeProvider.System, new FakeProcesses());
        store.Write(Record("0123456789abcdef") with { ProcessSessionId = "missing-sidecar" });

        (await source.CurrentAsync()).Should().BeNull();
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
        var payload = result.Payload.Should().BeOfType<NetplayHostView>().Subject;
        payload.SessionId.Should().Be(sessionId);
        payload.Role.Should().Be("host");
        payload.Status.Should().Be("running");
        payload.Code.Should().Be("RLPARTY1:test");
        System.Text.Json.JsonSerializer.Serialize(
                payload, new System.Text.Json.JsonSerializerOptions(
                    System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"sessionId\"").And.Contain("\"code\"").And.Contain("\"status\"");
    }

    [Fact]
    public async Task BackgroundHost_ClearsAStaleRecordForTheReusedSessionId()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        store.Write(Record(sessionId) with { Status = "running", ProcessSessionId = "gone" });
        var daemon = new FakeDaemon
        {
            OnSubmit = (_, _) => store.Write(Record(sessionId) with
            {
                ProcessSessionId = "fresh",
                StartedAt = DateTimeOffset.UtcNow.AddSeconds(1),
            }),
        };
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon,
            daemonHosted: false,
            processes: new FakeProcesses());

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        daemon.Submitted.Should().Be(1);
        store.Read(sessionId)!.ProcessSessionId.Should().Be("fresh");
    }

    [Fact]
    public async Task BackgroundHost_RefusesAReusedSessionIdWithALiveSidecar()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var live = new FakeSession(4242) { HasExited = false };
        store.Write(Record(sessionId) with { ProcessSessionId = live.Id });
        var daemon = new FakeDaemon();
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon,
            daemonHosted: false,
            processes: new FakeProcesses(live));

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.session-exists");
        daemon.Submitted.Should().Be(0);
        store.Read(sessionId).Should().NotBeNull();
    }

    [Fact]
    public async Task BackgroundHost_TimeoutCancelsTheDaemonOperation()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var daemon = new FakeDaemon();
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon,
            backgroundReadyTimeout: TimeSpan.FromMilliseconds(80));

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.background-submit-failed");
        daemon.Cancelled.Should().Contain("party:" + sessionId);
        store.Read(sessionId).Should().BeNull();
    }

    [Fact]
    public async Task BackgroundJoin_ReturnsTheTypedJoinPayload()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var daemon = new FakeDaemon
        {
            OnSubmit = (_, _) => store.Write(new PartySessionRecord(
                sessionId,
                "join",
                "party:" + sessionId,
                "fake",
                Code: null,
                Address: "127.0.0.1:54321",
                Port: 54321,
                UdpPort: null,
                StartedAt: DateTimeOffset.UtcNow,
                ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
                Status: "running",
                Error: null)),
        };
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon);

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(
                "RLPARTY1:placeholder", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        var payload = result.Payload.Should().BeOfType<NetplayJoinView>().Subject;
        payload.SessionId.Should().Be(sessionId);
        payload.Role.Should().Be("join");
        payload.Address.Should().Be("127.0.0.1:54321");
        payload.Port.Should().Be(54321);
        payload.Status.Should().Be("running");
        result.Fields.Should().Contain(field =>
            field.Label == "Address" && field.Value == "127.0.0.1:54321");
    }

    [Fact]
    public async Task Status_EmptyStoreReturnsAnEmptyTypedPayload()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeDaemon());

        var result = await operations.ExecuteAsync(
            "party.status", new PartyStatusInput(), new FakeContext(), CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Payload.Should().BeOfType<NetplaySessionsView>()
            .Which.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task Leave_RemovesTheRecordAndReturnsPayloadWhenDaemonCancelThrows()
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
            new FakeDaemon { CancelThrows = true });

        var result = await operations.ExecuteAsync(
            "party.leave",
            new PartyLeaveInput(record.SessionId),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        store.Read(record.SessionId).Should().BeNull();
        var payload = result.Payload.Should().BeOfType<NetplayLeaveView>().Subject;
        payload.Stopped.Should().Be(0);
        payload.Cleared.Should().Be(1);
        System.Text.Json.JsonSerializer.Serialize(
                payload, new System.Text.Json.JsonSerializerOptions(
                    System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"stopped\"").And.Contain("\"cleared\"");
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

    [Fact]
    public async Task Status_ALiveDurableSidecarWinsOverAMissingDaemonOperation()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef") with
        {
            ProcessSessionId = "fake-session",
            ProcessId = 4242,
        };
        store.Write(record);
        var process = new FakeSession(record.ProcessId!.Value) { HasExited = false };
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeDaemon { StatusResult = new Dictionary<string, string>(StringComparer.Ordinal) },
            daemonHosted: false,
            processes: new FakeProcesses(process));

        var result = await operations.ExecuteAsync(
            "party.status",
            new PartyStatusInput(),
            new FakeContext(),
            CancellationToken.None);

        result.Payload.Should().BeOfType<NetplaySessionsView>()
            .Which.Sessions.Should().ContainSingle()
            .Which.Status.Should().Be("running");
    }

    [Fact]
    public async Task Leave_StopsTheDurableSidecarAndRemovesTheRecord()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef") with
        {
            ProcessSessionId = "fake-session",
            ProcessId = 4242,
        };
        store.Write(record);
        var process = new FakeSession(record.ProcessId!.Value) { HasExited = false };
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeDaemon { CancelResult = false },
            daemonHosted: false,
            processes: new FakeProcesses(process));

        var result = await operations.ExecuteAsync(
            "party.leave",
            new PartyLeaveInput(record.SessionId),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.StopCalls.Should().BeGreaterThan(0);
        result.Fields.Should().Contain(field => field.Label == "Stopped" && field.Value == "1");
        store.Read(record.SessionId).Should().BeNull();
    }

    [Fact]
    public async Task Leave_AMissingDurableSidecarIsNotRunningAndCanBeCleared()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var record = Record("0123456789abcdef") with
        {
            ProcessSessionId = "proc-missing",
            ProcessId = 4242,
        };
        store.Write(record);
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeDaemon { CancelResult = false },
            daemonHosted: false,
            processes: new FakeProcesses());

        var status = await operations.ExecuteAsync(
            "party.status",
            new PartyStatusInput(),
            new FakeContext(),
            CancellationToken.None);
        status.Payload.Should().BeOfType<NetplaySessionsView>()
            .Which.Sessions.Should().ContainSingle()
            .Which.Status.Should().Be("not-running");

        var leave = await operations.ExecuteAsync(
            "party.leave",
            new PartyLeaveInput(record.SessionId),
            new FakeContext(),
            CancellationToken.None);
        leave.Succeeded.Should().BeTrue();
        leave.Fields.Should().Contain(field => field.Label == "Cleared");
        store.Read(record.SessionId).Should().BeNull();
    }

    [Fact]
    public async Task HostedBackground_RecordsTheDurableSessionIdAndPid()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeSession(4242)
        {
            HasExited = false,
            Wait = _ => release.Task.ContinueWith(
                _ => new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero),
                TaskScheduler.Default),
        };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady("endpoint", "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon: null,
            daemonHosted: true,
            processes: null);

        var run = operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565,
                Game: "fake",
                Background: true,
                SessionId: sessionId,
                Yes: true),
            new FakeContext(),
            CancellationToken.None);

        PartySessionRecord? record = null;
        for (var attempt = 0; attempt < 100 && record is null; attempt++)
        {
            record = store.Read(sessionId);
            if (record is null)
                await Task.Delay(10);
        }

        record.Should().NotBeNull();
        record!.ProcessSessionId.Should().Be(process.Id);
        record.ProcessId.Should().Be(4242);
        release.SetResult();
        (await run).Succeeded.Should().BeTrue();

        // The command child leaving must not remove the record a later process uses.
        store.Read(sessionId).Should().NotBeNull();
    }

    [Fact]
    public async Task ForegroundHost_WritesAControlRecordAndRemovesItOnExit()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeSession(4242)
        {
            HasExited = false,
            Wait = _ => release.Task.ContinueWith(
                _ => new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero),
                TaskScheduler.Default),
        };
        string? controlToken = null;
        var admission = false;
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, token, prompt, _, _, _) =>
            {
                controlToken = token;
                admission = prompt;
                return Task.FromResult(((IProcessSession)process, new SidecarReady(
                    "endpoint", "id", null, ControlPort: 7878, Admission: true)));
            },
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store);

        var run = operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 25565, Game: "fake", Yes: true, Admission: true),
            new FakeContext(),
            CancellationToken.None);

        PartySessionRecord? record = null;
        for (var attempt = 0; attempt < 100 && record is null; attempt++)
        {
            record = store.List().SingleOrDefault();
            if (record is null)
                await Task.Delay(10);
        }

        record.Should().NotBeNull();
        admission.Should().BeTrue();
        controlToken.Should().NotBeNullOrEmpty();
        record!.Admission.Should().BeTrue();
        record.ControlPort.Should().Be(7878);
        record.ControlToken.Should().Be(controlToken);
        record.ProcessSessionId.Should().Be(process.Id);

        release.SetResult();
        (await run).Succeeded.Should().BeTrue();
        store.List().Should().BeEmpty();
    }

    [Fact]
    public async Task HostedCancellationLeavesTheDurableSidecarRunning()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242)
        {
            HasExited = false,
            Wait = async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero);
            },
        };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady("endpoint", "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            daemon: null,
            daemonHosted: true,
            processes: null);
        using var cancellation = new CancellationTokenSource();

        var run = operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565,
                Game: "fake",
                Background: true,
                SessionId: sessionId,
                Yes: true),
            new FakeContext(),
            cancellation.Token);

        PartySessionRecord? record = null;
        for (var attempt = 0; attempt < 100 && record is null; attempt++)
        {
            record = store.Read(sessionId);
            if (record is null)
                await Task.Delay(10);
        }

        record.Should().NotBeNull();
        cancellation.Cancel();
        (await run).Succeeded.Should().BeTrue();

        process.StopCalls.Should().Be(0);
        var durable = store.Read(sessionId);
        durable.Should().NotBeNull();
        durable!.ProcessSessionId.Should().Be(process.Id);
        durable.ProcessId.Should().Be(4242);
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
        public bool CancelThrows { get; init; }
        public IReadOnlyDictionary<string, string>? StatusResult { get; init; }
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
            Task.FromResult(StatusResult
                ?? operationIds.ToDictionary(id => id, _ => "running", StringComparer.Ordinal));

        public Task<bool> CancelAsync(string operationId, CancellationToken ct)
        {
            Cancelled.Add(operationId);
            if (CancelThrows)
                throw new InvalidOperationException("daemon cancel failed");
            return Task.FromResult(CancelResult);
        }
    }

    private sealed class ThrowingSidecar : IRookNetProcess
    {
        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort, int? udpPort, string token, IReadOnlyList<string> relays,
            string controlToken, bool admission, TimeSpan lifetime, bool watchParent,
            CancellationToken ct) =>
            throw new InvalidOperationException("background host must not start a sidecar");

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket, string token, IReadOnlyList<string> relays, bool reconnect,
            ushort localPort, int? udpLocalPort, TimeSpan lifetime, bool watchParent,
            CancellationToken ct) =>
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

    private sealed class FakeSidecar : IRookNetProcess
    {
        public Func<int?, int?, string, IReadOnlyList<string>, string, bool, TimeSpan, bool,
            CancellationToken, Task<(IProcessSession, SidecarReady)>> HostResult
        {
            get;
            init;
        } = (_, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("No host result configured.");

        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort, int? udpPort, string token, IReadOnlyList<string> relays,
            string controlToken, bool admission, TimeSpan lifetime, bool watchParent,
            CancellationToken ct) =>
            HostResult(tcpPort, udpPort, token, relays, controlToken, admission, lifetime, watchParent, ct);

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket, string token, IReadOnlyList<string> relays, bool reconnect,
            ushort localPort, int? udpLocalPort, TimeSpan lifetime, bool watchParent,
            CancellationToken ct) =>
            throw new InvalidOperationException("join is not used in this test");
    }

    private sealed class FakeSession(int? processId) : IProcessSession
    {
        public int StopCalls { get; private set; }

        public string Id => "fake-session";

        public int? ProcessId => processId;

        public bool HasExited { get; set; } = true;

        public int? ExitCode => null;

        public string? OutputPath => null;

        public Func<CancellationToken, Task<ProcessSessionResult>>? Wait { get; init; }

        public Task<ProcessSessionResult> WaitAsync(CancellationToken ct = default) =>
            Wait?.Invoke(ct)
            ?? Task.FromResult(new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero));

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            HasExited = true;
            return Task.CompletedTask;
        }

        public Task<string> ReadOutputAsync(int maxChars = 64 * 1024, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeProcesses(params IProcessSession[] sessions) : IProcessSessions
    {
        public Task<IProcessSession> StartAsync(ProcessSessionSpec spec, CancellationToken ct = default) =>
            throw new InvalidOperationException("the test does not start processes");

        public IReadOnlyList<IProcessSession> List() => sessions;

        public IProcessSession? Find(string id) =>
            sessions.FirstOrDefault(session => session.Id == id);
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
