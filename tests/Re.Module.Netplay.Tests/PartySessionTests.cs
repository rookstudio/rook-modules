using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Re.Abi;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Platform;

namespace Re.Module.Netplay.Tests;

/// <summary>Session records are local capabilities with a small lifecycle; the durable sidecar
/// process session is the source of truth for whether a background session is alive.</summary>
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
    public void Store_TelemetryNamespaceDoesNotCollideWithDotStatsSessionIds()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        const string baseId = "0123456789abcdef";
        const string suffixed = baseId + ".stats";

        store.Write(Record(baseId));
        store.Write(Record(suffixed));

        store.TelemetryPath(baseId).Should().Be(
            Path.Combine(store.Root, "telemetry", baseId + ".json"));
        store.TelemetryPath(baseId).Should().NotBe(
            Path.Combine(store.Root, suffixed + ".json"));
        const string stats = "{\"event\":\"stats\",\"rttMs\":17}";
        File.WriteAllText(store.TelemetryPath(baseId), stats);

        store.ReadTelemetry(baseId).Should().Be(stats);
        store.ReadTelemetry(suffixed).Should().BeNull();
        store.Read(suffixed).Should().NotBeNull();
        store.List().Select(record => record.SessionId)
            .Should().BeEquivalentTo([baseId, suffixed]);

        store.Remove(baseId);

        store.Read(baseId).Should().BeNull();
        store.ReadTelemetry(baseId).Should().BeNull();
        store.Read(suffixed).Should().NotBeNull();
        store.List().Should().ContainSingle(record => record.SessionId == suffixed);
    }

    [Fact]
    public async Task Store_ConcurrentStaleClaimTakeoverGrantsExactlyOneReservation()
    {
        using var paths = new TempPaths();
        var storeA = new PartySessionStore(paths);
        var storeB = new PartySessionStore(paths);
        const string sessionId = "0123456789abcdef";
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Directory.CreateDirectory(storeA.Root);
        var claimPath = Path.Combine(storeA.Root, sessionId + ".claim");
        File.WriteAllText(
            claimPath,
            JsonSerializer.Serialize(
                new PartySessionClaim(
                    Guid.NewGuid(), 999, DateTimeOffset.UtcNow.AddMinutes(-10)),
                json));
        File.SetLastWriteTimeUtc(claimPath, DateTime.UtcNow.AddMinutes(-10));

        var reservations = await Task.WhenAll(
            Task.Run(() => storeA.TryReserve(sessionId)),
            Task.Run(() => storeB.TryReserve(sessionId)));

        var winners = reservations.Where(reservation => reservation is not null).ToArray();
        winners.Should().ContainSingle();
        storeA.TryReserve(sessionId).Should().BeNull(
            "the winner still owns the per-id lock");
        var current = JsonSerializer.Deserialize<PartySessionClaim>(
            File.ReadAllText(claimPath), json);
        current.Should().NotBeNull();
        current!.Token.Should().NotBe(Guid.Empty);

        winners[0]!.Dispose();
        File.Exists(claimPath).Should().BeFalse(
            "the owner deletes its own claim metadata on dispose");
        var retry = storeB.TryReserve(sessionId);
        retry.Should().NotBeNull();
        retry!.Dispose();
    }

    [Fact]
    public void Store_DisposeDoesNotDeleteASuccessorClaimWithADifferentToken()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        const string sessionId = "0123456789abcdef";
        var reservation = store.TryReserve(sessionId);
        reservation.Should().NotBeNull();
        var claimPath = Path.Combine(store.Root, sessionId + ".claim");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var successor = new PartySessionClaim(Guid.NewGuid(), 4242, DateTimeOffset.UtcNow);
        File.WriteAllText(claimPath, JsonSerializer.Serialize(successor, json));

        reservation!.Dispose();

        File.Exists(claimPath).Should().BeTrue(
            "disposing an older owner must not remove a successor's claim");
        var current = JsonSerializer.Deserialize<PartySessionClaim>(
            File.ReadAllText(claimPath), json);
        current!.Token.Should().Be(successor.Token);
        File.Delete(claimPath);
    }

    [Fact]
    public async Task BackgroundHost_StartsADurableSidecarAndPublishesTheInvite()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242)
        {
            HasExited = false,
            Wait = _ => throw new InvalidOperationException(
                "a background command must not wait for the sidecar"),
        };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(
                    "endpoint" + new string('a', 128), "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));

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

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        result.Fields.Should().Contain(field => field.Label == "Code");
        sidecar.HostCalls.Should().Be(1);
        sidecar.LastWatchParent.Should().BeFalse(
            "the background sidecar must not watch the CLI process");
        process.StopCalls.Should().Be(0);
        var record = store.Read(sessionId);
        record.Should().NotBeNull();
        record!.ProcessSessionId.Should().Be(process.Id);
        record.ProcessId.Should().Be(4242);
        var payload = result.Payload.Should().BeOfType<NetplayHostView>().Subject;
        payload.SessionId.Should().Be(sessionId);
        payload.Role.Should().Be("host");
        payload.Status.Should().Be("running");
        payload.Code.Should().NotBeNullOrEmpty();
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
        var process = new FakeSession(4242) { HasExited = false };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(
                    "endpoint" + new string('a', 128), "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses());

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        sidecar.HostCalls.Should().Be(1);
        store.Read(sessionId)!.ProcessSessionId.Should().Be(process.Id);
    }

    [Fact]
    public async Task BackgroundHost_RefusesAReusedSessionIdWithALiveSidecar()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var live = new FakeSession(4242) { HasExited = false };
        store.Write(Record(sessionId) with { ProcessSessionId = live.Id });
        var sidecar = new FakeSidecar();
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(live));

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.session-exists");
        sidecar.HostCalls.Should().Be(0);
        store.Read(sessionId).Should().NotBeNull();
    }

    [Fact]
    public async Task BackgroundHost_StartFailureLeavesNoRecord()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) =>
                throw new InvalidOperationException("sidecar failed"),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses());

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Message.Should().Contain("sidecar failed");
        store.Read(sessionId).Should().BeNull();
    }

    [Fact]
    public async Task BackgroundJoin_ReturnsTheTypedJoinPayload()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242) { HasExited = false };
        var sidecar = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(null, null, 54321))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));
        var code = PartyCodec.Encode(new PartyInvite(
            Version: 1,
            SessionId: sessionId,
            GameId: "fake",
            Port: 25565,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Transport: "iroh"));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(code, Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        sidecar.JoinCalls.Should().Be(1);
        sidecar.LastWatchParent.Should().BeFalse(
            "the background sidecar must not watch the CLI process");
        process.StopCalls.Should().Be(0);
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
            new FakeProcesses());

        var result = await operations.ExecuteAsync(
            "party.status", new PartyStatusInput(), new FakeContext(), CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Payload.Should().BeOfType<NetplaySessionsView>()
            .Which.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task Leave_RemovesTheRecordAndReturnsPayloadWhenNoSidecarExists()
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
            new FakeProcesses());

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
    public async Task Leave_AllStopsEveryRememberedSidecar()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var first = new FakeSession(4101, "session-first") { HasExited = false };
        var second = new FakeSession(4102, "session-second") { HasExited = false };
        store.Write(Record("0123456789abcdef") with
        {
            ProcessSessionId = first.Id,
            ProcessId = 4101,
        });
        store.Write(Record("fedcba9876543210") with
        {
            ProcessSessionId = second.Id,
            ProcessId = 4102,
        });
        var operations = new NetplayOperations(
            new ThrowingSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(first, second));

        var result = await operations.ExecuteAsync(
            "party.leave",
            new PartyLeaveInput(All: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        first.StopCalls.Should().BeGreaterThan(0);
        second.StopCalls.Should().BeGreaterThan(0);
        result.Fields.Should().Contain(field => field.Label == "Stopped" && field.Value == "2");
        store.List().Should().BeEmpty();
        result.Payload.Should().BeOfType<NetplayLeaveView>()
            .Which.Stopped.Should().Be(2);
    }

    [Fact]
    public async Task Leave_ClearsAStaleRecordWithoutASidecar()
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
            new FakeProcesses());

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
    public async Task Status_ALiveDurableSidecarReportsRunning()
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
            new FakeProcesses(process));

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
            new FakeProcesses(process));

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
            new FakeProcesses());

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
    public async Task BackgroundHost_RecordsTheDurableSessionIdAndPid()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242)
        {
            HasExited = false,
            Wait = _ => throw new InvalidOperationException(
                "a background command must not wait for the sidecar"),
        };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(
                    "endpoint" + new string('a', 128), "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));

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

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        var record = store.Read(sessionId);
        record.Should().NotBeNull();
        record!.ProcessSessionId.Should().Be(process.Id);
        record.ProcessId.Should().Be(4242);
        result.Fields.Should().Contain(field => field.Label == "Status" && field.Value == "running");
        process.StopCalls.Should().Be(0);
        store.Read(sessionId).Should().NotBeNull(
            "the background record outlives the CLI process");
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
    public async Task BackgroundJoin_RefusesAReusedSessionIdWithALiveSidecar()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var live = new FakeSession(4242, "live-sidecar") { HasExited = false };
        store.Write(Record(sessionId) with { ProcessSessionId = live.Id });
        var sidecar = new FakeSidecar();
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(live));
        var code = PartyCodec.Encode(new PartyInvite(
            Version: 1,
            SessionId: sessionId,
            GameId: "fake",
            Port: 25565,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Transport: "iroh"));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(code, Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.session-exists");
        sidecar.JoinCalls.Should().Be(0);
        store.Read(sessionId).Should().NotBeNull();
    }

    [Fact]
    public async Task BackgroundHost_ConcurrentExplicitSessionIdStartsOneSidecarAndRejectsTheOther()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242) { HasExited = false };
        var sidecarStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSidecar = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sidecar = new FakeSidecar
        {
            HostResult = async (_, _, _, _, _, _, _, _, _) =>
            {
                sidecarStarted.TrySetResult();
                await releaseSidecar.Task;
                return ((IProcessSession)process, new SidecarReady(
                    "endpoint" + new string('a', 128), "id", null));
            },
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));

        var first = operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);
        await sidecarStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The first invocation holds the durable claim while its sidecar is starting and has not
        // written a record yet. A concurrent process racing on the explicit id must not start a
        // second sidecar or overwrite the first record.
        var second = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        second.Succeeded.Should().BeFalse();
        second.Error!.Code.Should().Be("netplay.session-exists");
        sidecar.HostCalls.Should().Be(1);
        process.StopCalls.Should().Be(0);

        releaseSidecar.TrySetResult();
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(5));
        firstResult.Succeeded.Should().BeTrue(firstResult.Error?.Message);
        sidecar.HostCalls.Should().Be(1);
        store.Read(sessionId).Should().NotBeNull();
        store.Read(sessionId)!.ProcessSessionId.Should().Be(process.Id);
    }

    [Fact]
    public async Task BackgroundHost_RecordWriteFailureStopsSidecarAndReleasesReservation()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242) { HasExited = false };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(
                    "endpoint" + new string('a', 128), "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));
        // A directory at the record path forces the post-start Write to fail after the sidecar
        // has already started.
        var blockedRecord = Path.Combine(store.Root, sessionId + ".json");
        Directory.CreateDirectory(blockedRecord);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.session-record-failed");
        sidecar.HostCalls.Should().Be(1);
        process.StopCalls.Should().BeGreaterThan(0);
        store.Read(sessionId).Should().BeNull();
        File.Exists(Path.Combine(store.Root, sessionId + ".claim")).Should().BeFalse(
            "a failed start must release the session-id claim");
    }

    [Fact]
    public async Task BackgroundHost_TelemetrySinkSurvivesCliExitAndPartyStatusReadsIt()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242) { HasExited = false };
        var sidecar = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(
                    "endpoint" + new string('a', 128), "id", null))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));

        var host = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(
                Port: 25565, Game: "fake", Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        host.Succeeded.Should().BeTrue(host.Error?.Message);
        sidecar.LastTelemetryFile.Should().NotBeNull();
        sidecar.LastTelemetryFile!.Should().Be(store.TelemetryPath(sessionId));

        // The one-shot CLI that started the background sidecar is gone: its stdout pump is no
        // longer read. After the sidecar's stats interval it persists the latest snapshot to its
        // durable telemetry file, which a fresh `rl party status` invocation must observe.
        var statsJson = JsonSerializer.Serialize(new
        {
            @event = "stats",
            role = "host",
            rttMs = 17,
            path = "relay",
            relay = "https://relay.example/",
            sentBytes = 100,
            receivedBytes = 200,
            connections = 2,
            state = "connected",
            reconnects = 0,
            updatedAt = 1234567890123L,
        });
        var sidecarStats = Task.Run(async () =>
        {
            await Task.Delay(100);
            await File.WriteAllTextAsync(sidecar.LastTelemetryFile!, statsJson);
        });

        var statusOperations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));
        NetplaySessionView? view = null;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var status = await statusOperations.ExecuteAsync(
                "party.status",
                new PartyStatusInput(),
                new FakeContext(),
                CancellationToken.None);
            status.Succeeded.Should().BeTrue(status.Error?.Message);
            view = status.Payload.Should().BeOfType<NetplaySessionsView>().Subject
                .Sessions.Should().ContainSingle().Subject;
            if (view.RttMs == 17)
                break;
            await Task.Delay(20);
        }
        await sidecarStats;

        view.Should().NotBeNull();
        view!.SessionId.Should().Be(sessionId);
        view.Status.Should().Be("running");
        view.RttMs.Should().Be(17);
        view.Path.Should().Be("relay");
        view.Relay.Should().Be("https://relay.example/");
        view.SentBytes.Should().Be(100);
        view.ReceivedBytes.Should().Be(200);
        view.Connections.Should().Be(2);
        view.ConnectionState.Should().Be("connected");
        view.Reconnects.Should().Be(0);
        view.TelemetryAt.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task BackgroundJoin_RecordWriteFailureStopsSidecarAndReleasesReservation()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var sessionId = "0123456789abcdef";
        var process = new FakeSession(4242) { HasExited = false };
        var sidecar = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)process, new SidecarReady(null, null, 25565))),
        };
        var operations = new NetplayOperations(
            sidecar,
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            new FakeProcesses(process));
        Directory.CreateDirectory(Path.Combine(store.Root, sessionId + ".json"));
        var code = PartyCodec.Encode(new PartyInvite(
            Version: 1,
            SessionId: sessionId,
            GameId: "fake",
            Port: 25565,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Transport: "iroh"));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(code, Background: true, SessionId: sessionId, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.session-record-failed");
        sidecar.JoinCalls.Should().Be(1);
        process.StopCalls.Should().BeGreaterThan(0);
        store.Read(sessionId).Should().BeNull();
        File.Exists(Path.Combine(store.Root, sessionId + ".claim")).Should().BeFalse();
    }

    [Fact]
    public async Task Store_TryReserveIsExclusiveUntilDisposed()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        const string sessionId = "0123456789abcdef";

        var reservation = store.TryReserve(sessionId);
        reservation.Should().NotBeNull();
        store.TryReserve(sessionId).Should().BeNull();
        var other = store.TryReserve("fedcba9876543210");
        other.Should().NotBeNull();
        other!.Dispose();

        reservation!.Dispose();
        var retry = store.TryReserve(sessionId);
        retry.Should().NotBeNull();
        retry!.Dispose();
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

    private sealed class ThrowingSidecar : IRookNetProcess
    {
        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort, int? udpPort, string token, IReadOnlyList<string> relays,
            string controlToken, bool admission, TimeSpan lifetime, bool watchParent,
            CancellationToken ct) =>
            throw new InvalidOperationException("this test must not start a sidecar");

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket, string token, IReadOnlyList<string> relays, bool reconnect,
            ushort localPort, int? udpLocalPort, TimeSpan lifetime, bool watchParent,
            CancellationToken ct) =>
            throw new InvalidOperationException("this test must not start a sidecar");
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
        public int HostCalls { get; private set; }

        public int JoinCalls { get; private set; }

        public bool? LastWatchParent { get; private set; }

        public string? LastTelemetryFile { get; private set; }

        public Func<int?, int?, string, IReadOnlyList<string>, string, bool, TimeSpan, bool,
            CancellationToken, Task<(IProcessSession, SidecarReady)>> HostResult
        {
            get;
            init;
        } = (_, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("No host result configured.");

        public Func<string, string, IReadOnlyList<string>, bool, ushort, int?, TimeSpan, bool,
            CancellationToken, Task<(IProcessSession, SidecarReady)>> JoinResult
        {
            get;
            init;
        } = (_, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("No join result configured.");

        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort, int? udpPort, string token, IReadOnlyList<string> relays,
            string controlToken, bool admission, TimeSpan lifetime, bool watchParent,
            CancellationToken ct)
        {
            HostCalls++;
            LastWatchParent = watchParent;
            return HostResult(
                tcpPort, udpPort, token, relays, controlToken, admission, lifetime, watchParent, ct);
        }

        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort, int? udpPort, string token, IReadOnlyList<string> relays,
            string controlToken, bool admission, TimeSpan lifetime, bool watchParent,
            CancellationToken ct, string? telemetryFile)
        {
            LastTelemetryFile = telemetryFile;
            return HostAsync(
                tcpPort, udpPort, token, relays, controlToken, admission, lifetime, watchParent, ct);
        }

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket, string token, IReadOnlyList<string> relays, bool reconnect,
            ushort localPort, int? udpLocalPort, TimeSpan lifetime, bool watchParent,
            CancellationToken ct)
        {
            JoinCalls++;
            LastWatchParent = watchParent;
            return JoinResult(
                endpointTicket, token, relays, reconnect, localPort, udpLocalPort, lifetime,
                watchParent, ct);
        }

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket, string token, IReadOnlyList<string> relays, bool reconnect,
            ushort localPort, int? udpLocalPort, TimeSpan lifetime, bool watchParent,
            CancellationToken ct, string? telemetryFile)
        {
            LastTelemetryFile = telemetryFile;
            return JoinAsync(
                endpointTicket, token, relays, reconnect, localPort, udpLocalPort, lifetime,
                watchParent, ct);
        }
    }

    private sealed class FakeSession(int? processId, string id = "fake-session") : IProcessSession
    {
        public int StopCalls { get; private set; }

        public string Id => id;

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
