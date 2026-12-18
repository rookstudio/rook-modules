using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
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
    public async Task Host_UnreachableRelayDirectoryUrl_RefusesBeforeStartingTheSidecar()
    {
        var cachePath = Path.Combine(
            Path.GetTempPath(), "netplay-cache-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var environment = new FakeEnvironment(string.Empty, new Dictionary<string, string>
            {
                ["ROOK_NET_RELAY_DIRECTORY_URL"] =
                    $"http://127.0.0.1:{ClosedPort()}/relays.json",
                ["ROOK_NET_RELAY_DIRECTORY_KEY"] = "unused",
                ["ROOK_NET_RELAY_DIRECTORY_CACHE"] = cachePath,
            });
            var process = new FakeSidecar();
            var operations = Operations(process, new FakeGame("fake", 0), environment);

            var result = await operations.ExecuteAsync(
                "party.host",
                new PartyHostInput(Port: 0, Game: "fake", Yes: true),
                new FakeContext(),
                CancellationToken.None);

            result.Succeeded.Should().BeFalse();
            result.Error!.Code.Should().Be(NetplayRelayResolver.DirectoryCode);
            process.HostCalls.Should().Be(0);
        }
        finally
        {
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task Join_UnreachableRelayDirectoryUrl_RefusesBeforeStartingTheSidecar()
    {
        var cachePath = Path.Combine(
            Path.GetTempPath(), "netplay-cache-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var environment = new FakeEnvironment(string.Empty, new Dictionary<string, string>
            {
                ["ROOK_NET_RELAY_DIRECTORY_URL"] =
                    $"http://127.0.0.1:{ClosedPort()}/relays.json",
                ["ROOK_NET_RELAY_DIRECTORY_KEY"] = "unused",
                ["ROOK_NET_RELAY_DIRECTORY_CACHE"] = cachePath,
            });
            var process = new FakeSidecar();
            var operations = Operations(process, new FakeGame("fake", null), environment);

            var result = await operations.ExecuteAsync(
                "party.join",
                new PartyJoinInput(Code(), LocalPort: 0, Launch: true, Yes: true),
                new FakeContext(),
                CancellationToken.None);

            result.Succeeded.Should().BeFalse();
            result.Error!.Code.Should().Be(NetplayRelayResolver.DirectoryCode);
            process.JoinCalls.Should().Be(0);
        }
        finally
        {
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task Host_AdapterPortIsPassedToTheSidecar()
    {
        var game = new FakeGame("fake", discoveredPort: 54321);
        var process = new FakeSidecar();
        var session = new FakeSession();
        process.HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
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
        var payload = result.Payload.Should().BeOfType<NetplayHostView>().Subject;
        payload.GameId.Should().Be("fake");
        payload.Port.Should().Be(54321);
        payload.Status.Should().Be("stopped");
        var json = JsonSerializer.Serialize(
            payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().Contain("\"sessionId\"").And.Contain("\"gameId\"").And.Contain("\"code\"");
        json.Should().NotContain("\"token\"").And.NotContain("\"controlToken\"")
            .And.NotContain("\"endpointTicket\"");
    }

    [Fact]
    public async Task Host_ForegroundPayloadNeverContainsSidecarSecrets()
    {
        var game = new FakeGame("fake", discoveredPort: 54321);
        var process = new FakeSidecar();
        var session = new FakeSession();
        string? sessionToken = null;
        string? controlToken = null;
        const string ticket = "endpoint" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        process.HostResult = (_, _, token, _, control, _, _, _) =>
        {
            sessionToken = token;
            controlToken = control;
            return Task.FromResult(
                ((IProcessSession)session, new SidecarReady(ticket, "id", null)));
        };
        var operations = Operations(process, game);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 25565, Game: "fake", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        var json = JsonSerializer.Serialize(
            result.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().Contain("\"code\"").And.Contain("\"sessionId\"").And.Contain("\"status\"");
        json.Should().NotContain(sessionToken!).And.NotContain(controlToken!).And.NotContain(ticket);
    }

    [Fact]
    public async Task Join_ForegroundWritesARecordAndReturnsTypedPayload()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var session = new FakeSession();
        var game = new FakeGame("fake", discoveredPort: null);
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)session, new SidecarReady(null, null, 54321))),
        };
        PartySessionRecord? duringRun = null;
        session.Wait = _ =>
        {
            duringRun = store.List().SingleOrDefault();
            return Task.FromResult(new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero));
        };
        var operations = new NetplayOperations(
            process, Games(game), new FakeConsole(), sessions: store);

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(Code(), LocalPort: 0, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        duringRun.Should().NotBeNull();
        duringRun!.Role.Should().Be("join");
        duringRun.Address.Should().Be("127.0.0.1:54321");
        duringRun.Port.Should().Be(54321);
        duringRun.ProcessSessionId.Should().Be(session.Id);
        store.List().Should().BeEmpty("a foreground session removes its record on exit");
        result.Fields.Should().Contain(field => field.Label == "Session" && field.Value == duringRun.SessionId);
        result.Fields.Should().Contain(field => field.Label == "Address" && field.Value == "127.0.0.1:54321");
        var payload = result.Payload.Should().BeOfType<NetplayJoinView>().Subject;
        payload.SessionId.Should().Be(duringRun.SessionId);
        payload.Address.Should().Be("127.0.0.1:54321");
        payload.Port.Should().Be(54321);
        payload.Status.Should().Be("stopped");
        var json = JsonSerializer.Serialize(
            payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().Contain("\"sessionId\"").And.Contain("\"address\"")
            .And.Contain("\"status\"").And.Contain("\"gameId\"");
    }

    [Fact]
    public async Task Join_BackgroundInvalidLocalPortStopsSidecarAndLeavesNoRecord()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var session = new FakeSession();
        var game = new FakeGame("fake", discoveredPort: null);
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)session, new SidecarReady(null, null, 0))),
        };
        var operations = new NetplayOperations(
            process, Games(game), new FakeConsole(), sessions: store);

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(
                Code(), LocalPort: 0, Background: true, SessionId: "0123456789abcdef", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.invalid-local-port");
        session.StopCalls.Should().BeGreaterThan(0);
        store.Read("0123456789abcdef").Should().BeNull();
    }

    [Fact]
    public async Task Host_BackgroundStartsSidecarDetachedAndReturnsRunning()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var session = new FakeSession();
        var process = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)session,
                    new SidecarReady("endpoint" + new string('a', 128), "id", null))),
        };
        var operations = new NetplayOperations(
            process,
            Games(new FakeGame("fake", null)),
            new FakeConsole(),
            sessions: store,
            processes: new FakeSessions(session));

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 25565, Game: "fake", Background: true, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message);
        process.LastWatchParent.Should().BeFalse();
        session.StopCalls.Should().Be(0);
        result.Payload.Should().BeOfType<NetplayHostView>()
            .Which.Status.Should().Be("running");
        store.List().Should().ContainSingle();
    }

    [Fact]
    public async Task Join_InvalidSidecarPort_StopsTheSession()
    {
        var game = new FakeGame("fake", discoveredPort: null);
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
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
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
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
                25565, null, "token", [], "control", false, TimeSpan.FromMinutes(1), true, cts.Token);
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
                25565, null, "token", [], "control", false, TimeSpan.FromMinutes(1),
                watchParent: false, CancellationToken.None);
            detached.Ready.EndpointTicket.Should().NotBeNull();
            sessions.LastSpec!.Environment.Should().NotContainKey("ROOK_NET_PARENT_PID");

            await sidecar.HostAsync(
                25565, null, "token", [], "control", false, TimeSpan.FromMinutes(1),
                watchParent: true, CancellationToken.None);
            sessions.LastSpec!.Environment.Should().ContainKey("ROOK_NET_PARENT_PID");
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    [Fact]
    public async Task Host_TelemetrySinkPathIsPassedToTheSidecarEnvironment()
    {
        var binaryPath = Path.Combine(
            Path.GetTempPath(), "rook-net-test-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(binaryPath, string.Empty);
        var telemetryFile = Path.Combine(
            Path.GetTempPath(), "rook-net-stats-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var session = new ReadySession();
            var sessions = new CapturingSessions(session);
            var environment = new FakeEnvironment(binaryPath);
            var sidecar = new RookNetProcess(
                sessions,
                new RookNetBinary(environment),
                environment);

            var launched = await sidecar.HostAsync(
                25565, null, "token", [], "control", false, TimeSpan.FromMinutes(1),
                watchParent: false, CancellationToken.None, telemetryFile);

            launched.Ready.EndpointTicket.Should().NotBeNull();
            sessions.LastSpec!.Environment.Should()
                .ContainKey("ROOK_NET_STATS_FILE")
                .WhoseValue.Should().Be(telemetryFile);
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
            HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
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
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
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
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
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
    public async Task Host_UsesSignedDirectoryRelaysAndEncodesThemIntoTheInvite()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var relay = $"http://127.0.0.1:{ClosedPort()}/";
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            file.Path,
            now.AddHours(-1),
            now.AddHours(1),
            [new NetplayRelayEntry(relay)],
            key);
        var environment = new FakeEnvironment(string.Empty, new Dictionary<string, string>
        {
            [NetplayRelayDirectory.EnvironmentVariable] = file.Path,
            [NetplayRelayDirectory.KeyEnvironmentVariable] = key.ExportSubjectPublicKeyInfoPem(),
        });
        var process = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(),
                    new SidecarReady("endpoint" + new string('a', 128), "id", null))),
        };
        var operations = Operations(process, new FakeGame("fake", null), environment);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 25565, Game: "fake", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.LastRelays.Should().Equal(relay);
        var code = result.Fields.Single(field => field.Label == "Code").Value!;
        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out var invite, out var error)
            .Should().BeTrue(error);
        invite.Relays.Should().Equal(relay);
    }

    [Fact]
    public async Task Host_RevocationsFilterTheConfiguredDirectory()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var directory = new RelayTestFile();
        using var revocations = new RelayTestFile();
        var kept = $"http://127.0.0.1:{ClosedPort()}/";
        var revoked = $"http://127.0.0.1:{ClosedPort()}/";
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            directory.Path,
            now.AddHours(-1),
            now.AddHours(1),
            [new NetplayRelayEntry(revoked), new NetplayRelayEntry(kept)],
            key);
        RelayTestData.WriteRevocations(
            revocations.Path,
            now.AddHours(-1),
            now.AddHours(1),
            [revoked],
            key);
        var environment = new FakeEnvironment(string.Empty, new Dictionary<string, string>
        {
            [NetplayRelayDirectory.EnvironmentVariable] = directory.Path,
            [NetplayRelayDirectory.KeyEnvironmentVariable] = key.ExportSubjectPublicKeyInfoPem(),
            [NetplayRelayRevocations.EnvironmentVariable] = revocations.Path,
            [NetplayRelayRevocations.KeyEnvironmentVariable] = key.ExportSubjectPublicKeyInfoPem(),
        });
        var process = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(),
                    new SidecarReady("endpoint" + new string('a', 128), "id", null))),
        };
        var operations = Operations(process, new FakeGame("fake", null), environment);

        var result = await operations.ExecuteAsync(
            "party.host",
            new PartyHostInput(Port: 25565, Game: "fake", Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error?.Message ?? string.Empty);
        process.LastRelays.Should().Equal(kept);
    }

    [Fact]
    public async Task Join_InvalidConfiguredDirectory_RefusesBeforeStartingTheSidecar()
    {
        using var file = new RelayTestFile();
        var environment = new FakeEnvironment(string.Empty, new Dictionary<string, string>
        {
            [NetplayRelayDirectory.EnvironmentVariable] = file.Path,
        });
        var process = new FakeSidecar();
        var operations = Operations(process, new FakeGame("fake", null), environment);

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(
                Code(relays: ["https://hint.example.net/"]),
                LocalPort: 0,
                Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("netplay.relay-directory");
        process.JoinCalls.Should().Be(0);
    }

    [Fact]
    public async Task Host_UnsignedDirectoryIsAcceptedOnlyWithTheDevelopmentOptIn()
    {
        using var file = new RelayTestFile();
        var relay = $"http://127.0.0.1:{ClosedPort()}/";
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            file.Path,
            now.AddHours(-1),
            now.AddHours(1),
            [new NetplayRelayEntry(relay)]);

        var refusedProcess = new FakeSidecar();
        var refused = await Operations(
                refusedProcess,
                new FakeGame("fake", null),
                new FakeEnvironment(string.Empty, new Dictionary<string, string>
                {
                    [NetplayRelayDirectory.EnvironmentVariable] = file.Path,
                }))
            .ExecuteAsync(
                "party.host",
                new PartyHostInput(Port: 25565, Game: "fake", Yes: true),
                new FakeContext(),
                CancellationToken.None);

        var acceptedProcess = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(),
                    new SidecarReady("endpoint" + new string('a', 128), "id", null))),
        };
        var accepted = await Operations(
                acceptedProcess,
                new FakeGame("fake", null),
                new FakeEnvironment(string.Empty, new Dictionary<string, string>
                {
                    [NetplayRelayDirectory.EnvironmentVariable] = file.Path,
                    [NetplayRelayDirectory.AllowUnsignedEnvironmentVariable] = "1",
                }))
            .ExecuteAsync(
                "party.host",
                new PartyHostInput(Port: 25565, Game: "fake", Yes: true),
                new FakeContext(),
                CancellationToken.None);

        refused.Succeeded.Should().BeFalse();
        refused.Error!.Code.Should().Be("netplay.relay-directory");
        refusedProcess.HostCalls.Should().Be(0);
        accepted.Succeeded.Should().BeTrue();
        acceptedProcess.LastRelays.Should().Equal(relay);
    }

    [Fact]
    public async Task Host_ExplicitRelayWinsOverASignedDirectory()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var file = new RelayTestFile();
        var now = DateTimeOffset.UtcNow;
        RelayTestData.WriteDirectory(
            file.Path,
            now.AddHours(-1),
            now.AddHours(1),
            [new NetplayRelayEntry($"http://127.0.0.1:{ClosedPort()}/")],
            key);
        var process = new FakeSidecar
        {
            HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(),
                    new SidecarReady("endpoint" + new string('a', 128), "id", null))),
        };
        var environment = new FakeEnvironment(string.Empty, new Dictionary<string, string>
        {
            [NetplayRelayDirectory.EnvironmentVariable] = file.Path,
            [NetplayRelayDirectory.KeyEnvironmentVariable] = key.ExportSubjectPublicKeyInfoPem(),
        });

        var result = await Operations(process, new FakeGame("fake", null), environment)
            .ExecuteAsync(
                "party.host",
                new PartyHostInput(
                    Port: 25565,
                    Game: "fake",
                    Relay: "https://explicit.example/",
                    Yes: true),
                new FakeContext(),
                CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.LastRelays.Should().Equal("https://explicit.example/");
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
                "control-secret",
                true,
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

    [Fact]
    public async Task Host_ParsesControlPortAndAdmissionAndPassesTheControlToken()
    {
        var binaryPath = Path.Combine(
            Path.GetTempPath(), "rook-net-test-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(binaryPath, string.Empty);
        try
        {
            var session = new ReadySession(
                "{\"event\":\"hosting\",\"ticket\":\"endpoint\",\"controlPort\":7878,"
                + "\"admission\":\"prompt\"}");
            var sessions = new CapturingSessions(session);
            var environment = new FakeEnvironment(binaryPath);
            var sidecar = new RookNetProcess(
                sessions, new RookNetBinary(environment), environment);

            var host = await sidecar.HostAsync(
                25565, null, "session-token", [], "control-secret", true,
                TimeSpan.FromMinutes(1), watchParent: false, CancellationToken.None);

            host.Ready.ControlPort.Should().Be(7878);
            host.Ready.Admission.Should().BeTrue();
            var spec = sessions.LastSpec!;
            spec.Arguments.Should().Contain("--admission");
            spec.Environment["ROOK_NET_CONTROL_TOKEN"].Should().Be("control-secret");
            spec.Censor.Should().ContainKey("control-secret")
                .WhoseValue.Should().Be("<netplay-control-token>");
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    [Fact]
    public async Task Join_NoReconnectAddsTheFlagAndReconnectDoesNot()
    {
        var binaryPath = Path.Combine(
            Path.GetTempPath(), "rook-net-test-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(binaryPath, string.Empty);
        try
        {
            var session = new ReadySession("{\"event\":\"joined\",\"localPort\":54321}");
            var sessions = new CapturingSessions(session);
            var environment = new FakeEnvironment(binaryPath);
            var sidecar = new RookNetProcess(
                sessions, new RookNetBinary(environment), environment);

            await sidecar.JoinAsync(
                "endpoint", "token", [], reconnect: false, 0, null,
                TimeSpan.FromMinutes(1), watchParent: false, CancellationToken.None);
            sessions.LastSpec!.Arguments.Should().Contain("--no-reconnect");

            await sidecar.JoinAsync(
                "endpoint", "token", [], reconnect: true, 0, null,
                TimeSpan.FromMinutes(1), watchParent: false, CancellationToken.None);
            sessions.LastSpec!.Arguments.Should().NotContain("--no-reconnect");
        }
        finally
        {
            File.Delete(binaryPath);
        }
    }

    [Fact]
    public async Task Join_NoReconnectReachesTheSidecar()
    {
        var process = new FakeSidecar
        {
            JoinResult = (_, _, _, _, _, _, _, _) => Task.FromResult(
                ((IProcessSession)new FakeSession(),
                    new SidecarReady(null, null, 54321))),
        };
        var operations = Operations(process, new FakeGame("fake", null));

        var result = await operations.ExecuteAsync(
            "party.join",
            new PartyJoinInput(Code(), LocalPort: 0, NoReconnect: true, Yes: true),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        process.LastReconnect.Should().BeFalse();
    }

    [Fact]
    public async Task Status_ReturnsControlPeersAndNeverTheControlToken()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var session = new FakeSession
        {
            Output = "{\"event\":\"stats\",\"rttMs\":5,\"connections\":1,"
                + "\"state\":\"reconnecting\",\"reconnects\":2}\n",
        };
        const string controlToken = "control-secret-token";
        store.Write(new PartySessionRecord(
            "0123456789abcdef",
            "host",
            "party:0123456789abcdef",
            "fake",
            Code: null,
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Status: "running",
            Error: null,
            ProcessSessionId: session.Id,
            ProcessId: 4242,
            Admission: true,
            ControlPort: 7788,
            ControlToken: controlToken));
        var control = new FakeControl
        {
            List = new NetplayControlList(
                true, [new NetplayPeerView("abcdef123456", "pending", false)]),
        };
        var operations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            processes: new FakeSessions(session),
            environment: null,
            control: control);

        var result = await operations.ExecuteAsync(
            "party.status", new PartyStatusInput(), new FakeContext(), CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        var view = result.Payload.Should().BeOfType<NetplaySessionsView>().Subject
            .Sessions.Should().ContainSingle().Subject;
        view.Peers.Should().ContainSingle();
        view.Peers![0].Id.Should().Be("abcdef123456");
        view.Peers![0].State.Should().Be("pending");
        view.ConnectionState.Should().Be("reconnecting");
        view.Reconnects.Should().Be(2);
        control.Port.Should().Be(7788);
        control.Token.Should().Be(controlToken);
        JsonSerializer.Serialize(result.Payload).Should().NotContain(controlToken);
    }

    [Fact]
    public async Task Status_UnreadableControlKeepsPeersNullAndStillSucceeds()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var session = new FakeSession();
        store.Write(new PartySessionRecord(
            "0123456789abcdef",
            "host",
            "party:0123456789abcdef",
            "fake",
            Code: null,
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Status: "running",
            Error: null,
            ProcessSessionId: session.Id,
            ProcessId: 4242,
            Admission: true,
            ControlPort: 7788,
            ControlToken: "control-token"));
        var control = new FakeControl { Throw = true };
        var operations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            processes: new FakeSessions(session),
            environment: null,
            control: control);

        var result = await operations.ExecuteAsync(
            "party.status", new PartyStatusInput(), new FakeContext(), CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        var view = result.Payload.Should().BeOfType<NetplaySessionsView>().Subject
            .Sessions.Should().ContainSingle().Subject;
        view.Peers.Should().BeNull();
    }

    [Theory]
    [InlineData("party.approve", "approve", "Approved")]
    [InlineData("party.deny", "deny", "Denied")]
    [InlineData("party.kick", "kick", "Kicked")]
    public async Task PeerCommands_SendTheRightControlCommandAndGuest(
        string operation, string command, string field)
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        store.Write(new PartySessionRecord(
            "0123456789abcdef",
            "host",
            "party:0123456789abcdef",
            "fake",
            Code: null,
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Status: "running",
            Error: null,
            Admission: true,
            ControlPort: 7788,
            ControlToken: "control-token"));
        var control = new FakeControl();
        var operations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            processes: null,
            environment: null,
            control: control);

        var result = await operations.ExecuteAsync(
            operation,
            new PartyPeerInput("0123456789abcdef", "abcdef123456"),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        control.Command.Should().Be(command);
        control.Guest.Should().Be("abcdef123456");
        control.Port.Should().Be(7788);
        control.Token.Should().Be("control-token");
        result.Fields.Should().Contain(f => f.Label == field && f.Value == "abcdef123456");
        result.Fields.Should().Contain(f => f.Label == "Guest" && f.Value == "abcdef123456");
        var payload = result.Payload.Should().BeOfType<NetplayPeerActionView>().Subject;
        payload.Action.Should().Be(command);
        payload.Outcome.Should().Be(field);
        payload.SessionId.Should().Be("0123456789abcdef");
        payload.Guest.Should().Be("abcdef123456");
        var json = JsonSerializer.Serialize(
            payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().Contain("\"action\"").And.Contain("\"outcome\"")
            .And.Contain("\"guest\"").And.Contain("\"sessionId\"");
    }

    [Fact]
    public void Telemetry_OutOfRangeTimestampIsIgnoredInsteadOfThrowing()
    {
        const string output =
            "{\"event\":\"stats\",\"rttMs\":12,\"updatedAt\":9223372036854775807}\n"
            + "{\"event\":\"stats\",\"rttMs\":13,\"updatedAt\":-9223372036854775808}\n"
            + "{not json}\n";

        var telemetry = NetplayTelemetry.FindLast(output);

        telemetry.Should().NotBeNull();
        telemetry!.RttMs.Should().Be(13);
        telemetry.At.Should().BeNull();
    }

    [Fact]
    public async Task PeerCommand_ControlFailureIsAClearFailure()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        store.Write(new PartySessionRecord(
            "0123456789abcdef",
            "host",
            "party:0123456789abcdef",
            "fake",
            Code: null,
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Status: "running",
            Error: null,
            ControlPort: 7788,
            ControlToken: "control-token"));
        var control = new FakeControl
        {
            Response = new NetplayControlResponse(false, "no such guest"),
        };
        var operations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            processes: null,
            environment: null,
            control: control);

        var result = await operations.ExecuteAsync(
            "party.approve",
            new PartyPeerInput("0123456789abcdef", "abcdef"),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error!.Message.Should().Contain("no such guest");
    }

    private static NetplayOperations Operations(
        FakeSidecar process,
        FakeGame game,
        IPlatformEnvironment? environment = null)
    {
        return new NetplayOperations(process, Games(game), new FakeConsole(), environment: environment);
    }

    private static NetplayGameRegistry Games(FakeGame game)
    {
        var games = new NetplayGameRegistry();
        games.Register(game);
        return games;
    }

    private static int ClosedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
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

    private sealed class FakeControl : INetplayControlClient
    {
        public NetplayControlList List { get; set; } = new(false, []);

        public NetplayControlResponse Response { get; set; } = new(true, null);

        public bool Throw { get; set; }

        public int? Port { get; private set; }

        public string? Token { get; private set; }

        public string? Command { get; private set; }

        public string? Guest { get; private set; }

        public Task<NetplayControlList?> ListAsync(
            int port, string token, CancellationToken ct)
        {
            Port = port;
            Token = token;
            if (Throw)
                throw new IOException("control is unreachable");
            return Task.FromResult<NetplayControlList?>(List);
        }

        public Task<NetplayControlResponse> CommandAsync(
            int port, string token, string command, string? guest, CancellationToken ct)
        {
            Port = port;
            Token = token;
            Command = command;
            Guest = guest;
            return Task.FromResult(Response);
        }
    }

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

        public bool? LastWatchParent { get; private set; }

        public int? LastHostPort { get; private set; }

        public IReadOnlyList<string> LastRelays { get; private set; } = [];

        public Func<int?, int?, string, IReadOnlyList<string>, string, bool, TimeSpan, CancellationToken, Task<(IProcessSession, SidecarReady)>> HostResult
        {
            get;
            set;
        } = (_, _, _, _, _, _, _, _) => throw new InvalidOperationException("No host result configured.");

        public Func<string, string, IReadOnlyList<string>, bool, ushort, int?, TimeSpan, CancellationToken, Task<(IProcessSession, SidecarReady)>> JoinResult
        {
            get;
            set;
        } = (_, _, _, _, _, _, _, _) => throw new InvalidOperationException("No join result configured.");

        public int? LastUdpPort { get; private set; }

        public int? LastUdpLocalPort { get; private set; }

        public string? LastControlToken { get; private set; }

        public bool LastAdmission { get; private set; }

        public bool LastReconnect { get; private set; }

        public Task<(IProcessSession Process, SidecarReady Ready)> HostAsync(
            int? tcpPort,
            int? udpPort,
            string token,
            IReadOnlyList<string> relays,
            string controlToken,
            bool admission,
            TimeSpan lifetime,
            bool watchParent,
            CancellationToken ct)
        {
            HostCalls++;
            LastWatchParent = watchParent;
            LastHostPort = tcpPort;
            LastUdpPort = udpPort;
            LastRelays = relays;
            LastControlToken = controlToken;
            LastAdmission = admission;
            return HostResult(tcpPort, udpPort, token, relays, controlToken, admission, lifetime, ct);
        }

        public Task<(IProcessSession Process, SidecarReady Ready)> JoinAsync(
            string endpointTicket,
            string token,
            IReadOnlyList<string> relays,
            bool reconnect,
            ushort localPort,
            int? udpLocalPort,
            TimeSpan lifetime,
            bool watchParent,
            CancellationToken ct)
        {
            JoinCalls++;
            LastRelays = relays;
            LastUdpLocalPort = udpLocalPort;
            LastReconnect = reconnect;
            return JoinResult(endpointTicket, token, relays, reconnect, localPort, udpLocalPort, lifetime, ct);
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

        public Func<CancellationToken, Task<ProcessSessionResult>>? Wait { get; set; }

        public Task<ProcessSessionResult> WaitAsync(CancellationToken ct = default) =>
            Wait?.Invoke(ct)
            ?? Task.FromResult(new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero));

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

    private sealed class ReadySession(
        string output = "{\"event\":\"hosting\",\"ticket\":\"endpoint\"}") : IProcessSession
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
            Task.FromResult(output);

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
