using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

namespace Re.Module.Netplay.Tests;

/// <summary>The private netplay exchange previews and joins explicit invites, copies an active host
/// invitation, lists real session summaries and resolves hostable games with their display names.
/// Invite codes, sidecar tokens and control tokens never appear in the snapshot, session list,
/// preview, join reply or status payload.</summary>
public sealed class NetplaySurfaceExchangeTests
{
    [Fact]
    public void ExchangeDeclaresOnlyKnownActionsAndEffectBoundJoin()
    {
        using var paths = new TempPaths();
        var provider = NewProvider(paths, out _, out _, out _);

        provider.Exchanges.Keys.Should().BeEquivalentTo(
            NetplaySurfaceProvider.PreviewInviteAction,
            NetplaySurfaceProvider.JoinAction,
            NetplaySurfaceProvider.SessionsAction,
            NetplaySurfaceProvider.InviteAction,
            NetplaySurfaceProvider.GamesAction);
        provider.Exchanges[NetplaySurfaceProvider.PreviewInviteAction].Should().BeEmpty();
        provider.Exchanges[NetplaySurfaceProvider.SessionsAction].Should().BeEmpty();
        provider.Exchanges[NetplaySurfaceProvider.InviteAction].Should().BeEmpty();
        provider.Exchanges[NetplaySurfaceProvider.GamesAction].Should().BeEmpty();
        provider.Exchanges[NetplaySurfaceProvider.JoinAction].Should().BeEquivalentTo(
            SurfaceFormEffects.Network,
            SurfaceFormEffects.Process,
            SurfaceFormEffects.Write);
        provider.Should().BeAssignableTo<ISurfaceExchangeProvider>();
    }

    [Fact]
    public async Task PreviewInviteParsesBoundsAndResolvesTheGameDisplayName()
    {
        using var paths = new TempPaths();
        var games = new NetplayGameRegistry();
        var statuses = new GameStatusRegistry();
        statuses.Add(new FakeStatus("eco:minecraft", "Minecraft"));
        var provider = NewProvider(
            paths,
            out _,
            out _,
            out _,
            games: games,
            statuses: statuses);
        var code = InviteCode(
            gameId: "minecraft",
            hostName: "  Alice\u0001  ",
            port: 25565,
            udpPort: 25566,
            protocol: "tcp+udp");

        var result = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.PreviewInviteAction,
                Input: "  " + code + "  "),
            CancellationToken.None);

        result.Revision.Should().Be(NetplaySurfaceProvider.InvitationRevision(code));
        result.Revision.Should().MatchRegex("^[0-9a-f]{64}$");
        result.Output.Should().NotBeNull();
        result.Output!.Should().NotContain("RLPARTY1")
            .And.NotContain("endpoint")
            .And.NotContain("token-token-token-token-token");
        using var document = JsonDocument.Parse(result.Output!);
        var root = document.RootElement;
        root.GetProperty("sessionId").GetString().Should().Be("0123456789abcdef");
        root.GetProperty("gameId").GetString().Should().Be("minecraft");
        root.GetProperty("gameName").GetString().Should().Be("Minecraft");
        root.GetProperty("hostName").GetString().Should().Be("Alice");
        root.GetProperty("port").GetInt32().Should().Be(25565);
        root.GetProperty("udpPort").GetInt32().Should().Be(25566);
        root.GetProperty("protocol").GetString().Should().Be("tcp+udp");
        DateTimeOffset.TryParse(
                root.GetProperty("expiresAt").GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedExpiry).Should().BeTrue();
        parsedExpiry.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task PreviewInviteRefusesInvalidAndExpiredCodes()
    {
        using var paths = new TempPaths();
        var provider = NewProvider(paths, out _, out _, out _);

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.PreviewInviteAction,
                    Input: "RLPARTY1:not-base64"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invalid-invite");

        var expired = InviteCode(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.PreviewInviteAction,
                    Input: expired),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invite-expired");
    }

    [Fact]
    public async Task JoinStartsABackgroundSidecarAndWritesTheLoopbackSession()
    {
        using var paths = new TempPaths();
        var (provider, store, processes, sidecar) = NewJoinHarness(paths);
        var code = InviteCode(gameId: "minecraft");
        var preview = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.PreviewInviteAction,
                Input: code),
            CancellationToken.None);

        var joined = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.JoinAction,
                Input: code,
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["launch"] = "false",
                },
                Revision: preview.Revision),
            CancellationToken.None);

        sidecar.JoinCalls.Should().Be(1);
        sidecar.LastWatchParent.Should().BeFalse(
            "the desktop join sidecar must outlive the request");
        sidecar.LastReconnect.Should().BeTrue();
        sidecar.LastLocalPort.Should().Be(0);
        sidecar.LastUdpLocalPort.Should().BeNull();
        sidecar.LastTicket.Should().Be("endpoint" + new string('a', 128));

        var record = store.List().Should().ContainSingle().Subject;
        record.Role.Should().Be("join");
        record.GameId.Should().Be("minecraft");
        record.Address.Should().Be("127.0.0.1:54321");
        record.Port.Should().Be(54321);
        record.Status.Should().Be("running");
        record.Code.Should().BeNull();
        processes.Find(record.ProcessSessionId!).Should().NotBeNull();

        joined.Output.Should().NotBeNull();
        joined.Output!.Should().NotContain("RLPARTY1")
            .And.NotContain("endpoint")
            .And.NotContain("token-token-token-token-token");
        using (var document = JsonDocument.Parse(joined.Output!))
        {
            var root = document.RootElement;
            root.GetProperty("sessionId").GetString().Should().Be(record.SessionId);
            root.GetProperty("gameId").GetString().Should().Be("minecraft");
            root.GetProperty("role").GetString().Should().Be("join");
            root.GetProperty("address").GetString().Should().Be("127.0.0.1:54321");
            root.GetProperty("port").GetInt32().Should().Be(54321);
            root.GetProperty("status").GetString().Should().Be("running");
            root.GetProperty("expiresAt").GetString().Should().NotBeNullOrEmpty();
        }

        var sessions = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.SessionsAction),
            CancellationToken.None);
        sessions.Output.Should().NotBeNull();
        using var sessionsDocument = JsonDocument.Parse(sessions.Output!);
        var row = sessionsDocument.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("sessionId").GetString().Should().Be(record.SessionId);
        row.GetProperty("state").GetString().Should().Be("running");
        row.GetProperty("live").GetBoolean().Should().BeTrue();
        row.GetProperty("address").GetString().Should().Be("127.0.0.1:54321");
        var stopItemId = row.GetProperty("stopItemId").GetString();
        stopItemId.Should().StartWith("netplay.stop.");

        var snapshot = await provider.ReadAsync(CancellationToken.None);
        snapshot.Sections.SelectMany(section => section.Items)
            .Should().Contain(item => item.Id == stopItemId && item.Form != null);
    }

    [Fact]
    public async Task JoinRefusesStaleRevisionExpiredInvalidAndUnsupportedOptions()
    {
        using var paths = new TempPaths();
        var (provider, _, _, sidecar) = NewJoinHarness(paths);
        var code = InviteCode();
        var revision = NetplaySurfaceProvider.InvitationRevision(code);

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.JoinAction,
                    Input: code,
                    Revision: new string('0', 64)),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.stale-revision");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.JoinAction,
                    Input: code,
                    Revision: null),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.stale-revision");

        var expired = InviteCode(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.JoinAction,
                    Input: expired,
                    Revision: NetplaySurfaceProvider.InvitationRevision(expired)),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invite-expired");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.JoinAction,
                    Input: "RLPARTY1:broken",
                    Revision: NetplaySurfaceProvider.InvitationRevision("RLPARTY1:broken")),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invalid-invite");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.JoinAction,
                    Input: code,
                    Options: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["launch"] = "true",
                    },
                    Revision: revision),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.launch-unsupported");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.JoinAction,
                    Input: code,
                    Options: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["relay"] = "https://example.invalid/",
                    },
                    Revision: revision),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invalid-options");

        sidecar.JoinCalls.Should().Be(0);
    }

    [Fact]
    public async Task InviteCopiesALiveHostCodeAndSessionsHideSecrets()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var live = new FakeProcessSession("host-session") { ProcessId = 4242 };
        processes.Add(live);
        var code = InviteCode(gameId: "eco:minecraft");
        var invite = Decode(code);
        store.Write(new PartySessionRecord(
            SessionId: "0123456789abcdef",
            Role: "host",
            OperationId: "party:0123456789abcdef",
            GameId: "eco:minecraft",
            Code: code,
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: invite.ExpiresAt,
            Status: "running",
            Error: null,
            ProcessSessionId: live.Id,
            ProcessId: 4242,
            ControlPort: 7788,
            ControlToken: "secret-control-token"));
        live.Output = "{\"event\":\"stats\",\"rttMs\":23,\"connections\":3}\n";
        var controls = new FakeControl
        {
            List = new NetplayControlList(
                true,
                [
                    new NetplayPeerView("peer-one", "approved", true),
                    new NetplayPeerView("peer-two", "approved", true),
                    new NetplayPeerView("peer-three", "pending", false),
                ]),
        };
        var games = new NetplayGameRegistry();
        games.Register(new FakeGame("minecraft"));
        var operations = new NetplayOperations(
            new FakeSidecar(),
            games,
            new FakeConsole(),
            store,
            processes,
            control: controls);
        var provider = new NetplaySurfaceProvider(
            games,
            store,
            processes,
            operations,
            new GameStatusRegistry());

        var copy = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.InviteAction,
                Input: "0123456789abcdef"),
            CancellationToken.None);

        copy.Output.Should().Be(code);
        copy.Revision.Should().BeNull();

        var sessions = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.SessionsAction),
            CancellationToken.None);
        controls.Token.Should().Be("secret-control-token");
        sessions.Output.Should().NotBeNull();
        sessions.Output!.Should().NotContain(code)
            .And.NotContain("RLPARTY1")
            .And.NotContain("secret-control-token");
        using var document = JsonDocument.Parse(sessions.Output!);
        var row = document.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("sessionId").GetString().Should().Be("0123456789abcdef");
        row.GetProperty("gameId").GetString().Should().Be("eco:minecraft");
        row.GetProperty("role").GetString().Should().Be("host");
        row.GetProperty("state").GetString().Should().Be("running");
        row.GetProperty("live").GetBoolean().Should().BeTrue();
        row.GetProperty("players").GetInt32().Should().Be(2);
        row.GetProperty("latencyMs").GetInt32().Should().Be(23);
        row.GetProperty("port").GetInt32().Should().Be(25565);
        var stopItemId = row.GetProperty("stopItemId").GetString();
        stopItemId.Should().StartWith("netplay.stop.");

        var snapshot = await provider.ReadAsync(CancellationToken.None);
        var snapshotItems = snapshot.Sections.SelectMany(section => section.Items).ToArray();
        snapshotItems.Should().Contain(item =>
            item.Id == stopItemId && item.Form != null);
        SnapshotText(snapshot).Should().NotContain(code)
            .And.NotContain("RLPARTY1")
            .And.NotContain("secret-control-token");
    }

    [Fact]
    public async Task InviteRefusesDeadJoinExpiredAndUnknownSessions()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var dead = new FakeProcessSession("dead-session") { ProcessId = 1, HasExited = true };
        var live = new FakeProcessSession("live-session") { ProcessId = 2 };
        processes.Add(dead);
        processes.Add(live);
        var now = DateTimeOffset.UtcNow;
        store.Write(new PartySessionRecord(
            "0123456789abcdef", "host", "party:0123456789abcdef", "minecraft",
            InviteCode(sessionId: "0123456789abcdef"), null, 25565, null, now,
            now.AddHours(1), "running", null, dead.Id, 1));
        store.Write(new PartySessionRecord(
            "fedcba9876543210", "join", "party:fedcba9876543210", "minecraft",
            null, "127.0.0.1:54321", 54321, null, now, now.AddHours(1), "running", null,
            live.Id, 2));
        var expired = InviteCode(
            sessionId: "1111222233334444", expiresAt: now.AddMinutes(-5));
        store.Write(new PartySessionRecord(
            "1111222233334444", "host", "party:1111222233334444", "minecraft",
            expired, null, 25565, null, now.AddHours(-1), now.AddMinutes(-5),
            "running", null, live.Id, 2));
        var games = new NetplayGameRegistry();
        var operations = new NetplayOperations(
            new FakeSidecar(),
            games,
            new FakeConsole(),
            store,
            processes);
        var provider = new NetplaySurfaceProvider(games, store, processes, operations);

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.InviteAction,
                    Input: "0123456789abcdef"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.session-not-running");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.InviteAction,
                    Input: "fedcba9876543210"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invite-unavailable");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.InviteAction,
                    Input: "1111222233334444"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invite-expired");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.InviteAction,
                    Input: "aaaaaaaaaaaaaaaa"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.session-not-found");

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.InviteAction,
                    Input: "../escape"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.session-not-found");
    }

    [Fact]
    public async Task SessionsSummarizeLiveStateAndFilterByGameAlias()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var hostProcess = new FakeProcessSession("host-process") { ProcessId = 10 };
        var joinProcess = new FakeProcessSession("join-process")
        {
            ProcessId = 11,
            HasExited = true,
        };
        processes.Add(hostProcess);
        processes.Add(joinProcess);
        var now = DateTimeOffset.UtcNow;
        var hostCode = InviteCode(gameId: "eco:minecraft", sessionId: "aaaaaaaaaaaaaaaa");
        store.Write(new PartySessionRecord(
            "aaaaaaaaaaaaaaaa", "host", "party:aaaaaaaaaaaaaaaa", "eco:minecraft",
            hostCode, null, 25565, 25565, now, now.AddHours(1), "running", null,
            hostProcess.Id, 10, ControlPort: 7788, ControlToken: "control-token"));
        store.Write(new PartySessionRecord(
            "bbbbbbbbbbbbbbbb", "join", "party:bbbbbbbbbbbbbbbb", "eco:terraria",
            null, "127.0.0.1:54321", 54321, null, now.AddMinutes(-1), now.AddHours(1),
            "running", null, joinProcess.Id, 11));
        hostProcess.Output = "{\"event\":\"stats\",\"rttMs\":17,\"connections\":1}\n";
        var controls = new FakeControl
        {
            List = new NetplayControlList(
                true,
                [new NetplayPeerView("peer-one", "approved", true)]),
        };
        var games = new NetplayGameRegistry();
        var operations = new NetplayOperations(
            new FakeSidecar(),
            games,
            new FakeConsole(),
            store,
            processes,
            control: controls);
        var provider = new NetplaySurfaceProvider(games, store, processes, operations);

        var all = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.SessionsAction),
            CancellationToken.None);
        using (var document = JsonDocument.Parse(all.Output!))
        {
            var rows = document.RootElement.EnumerateArray().ToArray();
            rows.Should().HaveCount(2);
            rows[0].GetProperty("sessionId").GetString().Should().Be("aaaaaaaaaaaaaaaa");
            rows[0].GetProperty("state").GetString().Should().Be("running");
            rows[0].GetProperty("live").GetBoolean().Should().BeTrue();
            rows[0].GetProperty("players").GetInt32().Should().Be(1);
            rows[0].GetProperty("latencyMs").GetInt32().Should().Be(17);
            rows[0].GetProperty("udpPort").GetInt32().Should().Be(25565);
            rows[1].GetProperty("sessionId").GetString().Should().Be("bbbbbbbbbbbbbbbb");
            rows[1].GetProperty("state").GetString().Should().Be("not-running");
            rows[1].GetProperty("live").GetBoolean().Should().BeFalse();
            rows[1].GetProperty("address").GetString().Should().Be("127.0.0.1:54321");
            rows[1].TryGetProperty("players", out var players).Should().BeTrue();
            players.ValueKind.Should().Be(JsonValueKind.Null);
        }

        var minecraft = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.SessionsAction,
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["gameId"] = "minecraft",
                }),
            CancellationToken.None);
        using (var document = JsonDocument.Parse(minecraft.Output!))
        {
            document.RootElement.EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("sessionId").GetString().Should().Be("aaaaaaaaaaaaaaaa");
        }

        var qualified = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.SessionsAction,
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["gameId"] = "eco:terraria",
                }),
            CancellationToken.None);
        using (var document = JsonDocument.Parse(qualified.Output!))
        {
            document.RootElement.EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("sessionId").GetString().Should().Be("bbbbbbbbbbbbbbbb");
        }

        var unrelated = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.SessionsAction,
                Options: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["gameId"] = "other:minecraft",
                }),
            CancellationToken.None);
        using (var document = JsonDocument.Parse(unrelated.Output!))
        {
            document.RootElement.EnumerateArray().Should().BeEmpty();
        }

        await FluentActions.Awaiting(() => provider.ExchangeAsync(
                new SurfaceExchangeRequest(
                    NetplaySurfaceProvider.SurfaceId,
                    NetplaySurfaceProvider.SessionsAction,
                    Options: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["unknown"] = "value",
                    }),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.invalid-options");
    }

    [Fact]
    public async Task GamesExposeDisplayNamesAliasGroupingAndSnapshotHostTargets()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var games = new NetplayGameRegistry();
        games.Register(new FakeGame("minecraft"));
        games.Register(new FakeGame("terraria"));
        var operations = new NetplayOperations(
            new FakeSidecar(),
            games,
            new FakeConsole(),
            store,
            processes);
        var statuses = new GameStatusRegistry();
        statuses.Add(new FakeStatus("eco:minecraft", "Minecraft"));
        statuses.Add(new FakeStatus("eco:terraria", "Terraria"));
        var provider = new NetplaySurfaceProvider(
            games, store, processes, operations, statuses);
        var now = DateTimeOffset.UtcNow;
        store.Write(new PartySessionRecord(
            "cccccccccccccccc", "host", "party:cccccccccccccccc", "eco:minecraft",
            InviteCode(gameId: "eco:minecraft", sessionId: "cccccccccccccccc"),
            null, 25565, null, now, now.AddHours(1), "running", null));

        var snapshot = await provider.ReadAsync(CancellationToken.None);
        var items = snapshot.Sections.SelectMany(section => section.Items).ToArray();
        items.Should().Contain(item =>
            item.Id.StartsWith("netplay.game.", StringComparison.Ordinal)
            && item.Title == "Minecraft"
            && item.GameId == "eco:minecraft"
            && item.Subtitle!.Contains("Netplay adapter ready", StringComparison.Ordinal));
        items.Should().Contain(item =>
            item.Id.StartsWith("netplay.host.", StringComparison.Ordinal)
            && item.Title == "Host Minecraft"
            && item.GameId == "eco:minecraft"
            && item.Form != null);
        items.Should().Contain(item =>
            item.Title == "Host Terraria" && item.GameId == "eco:terraria");
        items.Should().NotContain(item =>
            item.Title == "Host this game"
            || item.Title == "eco:minecraft"
            || item.Title == "minecraft");
        items.Count(item =>
            item.Id.StartsWith("netplay.host.", StringComparison.Ordinal)
            && item.GameId == "eco:minecraft").Should().Be(1,
            "a short adapter id and its eco-qualified session must share one group");
        var hostItem = items.Single(item =>
            item.Id.StartsWith("netplay.host.", StringComparison.Ordinal)
            && item.GameId == "eco:minecraft");

        var result = await provider.ExchangeAsync(
            new SurfaceExchangeRequest(
                NetplaySurfaceProvider.SurfaceId,
                NetplaySurfaceProvider.GamesAction),
            CancellationToken.None);
        using var document = JsonDocument.Parse(result.Output!);
        var rows = document.RootElement.EnumerateArray().ToArray();
        rows.Should().HaveCount(2);
        var minecraft = rows.Single(row =>
            row.GetProperty("gameId").GetString() == "eco:minecraft");
        minecraft.GetProperty("displayName").GetString().Should().Be("Minecraft");
        minecraft.GetProperty("hostItemId").GetString().Should().Be(hostItem.Id);
        minecraft.GetProperty("hostRevision").GetString().Should().Be(hostItem.Form!.Revision);
        rows.Should().Contain(row =>
            row.GetProperty("gameId").GetString() == "eco:terraria"
            && row.GetProperty("displayName").GetString() == "Terraria");
        result.Output.Should().NotContain("Host this game");
    }

    [Fact]
    public async Task StatusPayloadNeverCarriesInviteCodesOrControlTokens()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var live = new FakeProcessSession("host-process") { ProcessId = 10 };
        processes.Add(live);
        const string code = "RLPARTY1:SUPER-SECRET-INVITE-CODE";
        const string control = "secret-control-token";
        store.Write(new PartySessionRecord(
            "0123456789abcdef", "host", "party:0123456789abcdef", "minecraft",
            code, null, 25565, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1),
            "running", null, live.Id, 10, ControlPort: 7788, ControlToken: control));
        var operations = new NetplayOperations(
            new FakeSidecar(),
            new NetplayGameRegistry(),
            new FakeConsole(),
            store,
            processes);

        var result = await operations.ExecuteAsync(
            "party.status",
            new PartyStatusInput(),
            new FakeContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        var json = JsonSerializer.Serialize(
            result.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().NotContain(code)
            .And.NotContain("RLPARTY1")
            .And.NotContain(control);
        var text = string.Join(" ", result.Fields.Select(field => $"{field.Label} {field.Value}"));
        text.Should().Contain("(invite)")
            .And.NotContain(code)
            .And.NotContain(control);
    }

    private static (NetplaySurfaceProvider Provider, PartySessionStore Store,
        FakeProcessSessions Processes, FakeSidecar Sidecar) NewJoinHarness(TempPaths paths)
    {
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var joinSession = new FakeProcessSession("join-session") { ProcessId = 4242 };
        processes.Add(joinSession);
        var sidecar = new FakeSidecar()
        {
            JoinResult = (_, _, _, _, _, _, _, _, _) => Task.FromResult((
                (IProcessSession)joinSession,
                new SidecarReady(null, null, 54321))),
        };
        var games = new NetplayGameRegistry();
        var operations = new NetplayOperations(
            sidecar,
            games,
            new FakeConsole(),
            store,
            processes);
        return (new NetplaySurfaceProvider(games, store, processes, operations),
            store,
            processes,
            sidecar);
    }

    private static NetplaySurfaceProvider NewProvider(
        TempPaths paths,
        out PartySessionStore store,
        out FakeProcessSessions processes,
        out FakeSidecar sidecar,
        NetplayGameRegistry? games = null,
        IGameStatusRegistry? statuses = null)
    {
        store = new PartySessionStore(paths);
        processes = new FakeProcessSessions();
        sidecar = new FakeSidecar();
        games ??= new NetplayGameRegistry();
        var operations = new NetplayOperations(
            sidecar,
            games,
            new FakeConsole(),
            store,
            processes);
        return new NetplaySurfaceProvider(games, store, processes, operations, statuses);
    }

    private static string InviteCode(
        string gameId = "minecraft",
        string sessionId = "0123456789abcdef",
        int port = 25565,
        int? udpPort = null,
        string protocol = "tcp",
        DateTimeOffset? expiresAt = null,
        string? hostName = null)
    {
        var udp = udpPort is not null;
        if (udp && protocol == "tcp")
            protocol = "tcp+udp";
        var invite = new PartyInvite(
            Version: udp ? 2 : 1,
            SessionId: sessionId,
            GameId: gameId,
            Port: port,
            EndpointTicket: "endpoint" + new string('a', 128),
            Token: "token-token-token-token-token",
            ExpiresAt: expiresAt ?? DateTimeOffset.UtcNow.AddHours(1),
            Transport: "iroh",
            HostName: hostName,
            UdpPort: udpPort,
            Protocol: protocol);
        return PartyCodec.Encode(invite);
    }

    private static PartyInvite Decode(string code)
    {
        PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out var invite, out var error)
            .Should().BeTrue(error);
        return invite;
    }

    private static string SnapshotText(ModuleSurface surface) =>
        string.Join(
            " ",
            surface.Sections.SelectMany(section => section.Items).SelectMany(item => new[]
            {
                item.Id,
                item.Title,
                item.Subtitle ?? string.Empty,
                item.GameId ?? string.Empty,
                item.Form?.Submit ?? string.Empty,
                item.Form?.Revision ?? string.Empty,
                string.Join(",", item.Form?.Effects ?? Array.Empty<string>()),
                string.Join(
                    " ",
                    item.Form?.Fields.SelectMany(field => new[]
                    {
                        field.Name,
                        field.Label,
                        field.Default ?? string.Empty,
                    }) ?? Array.Empty<string>()),
            }));

    private sealed class FakeGame(string id) : INetplayGame
    {
        public string GameId { get; } = id;

        public Task<NetplayHostEndpoint?> DiscoverHostAsync(CancellationToken ct) =>
            Task.FromResult<NetplayHostEndpoint?>(new NetplayHostEndpoint(25565));

        public Task<NetplayJoinResult> LaunchJoinAsync(
            string? instance,
            string host,
            int port,
            IExecutionContext context,
            CancellationToken ct) =>
            Task.FromResult(new NetplayJoinResult(true));
    }

    private sealed class FakeStatus(string id, string displayName) : IGameStatus
    {
        public string Id { get; } = id;

        public string DisplayName { get; } = displayName;

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Task.FromException<GameStatus>(new NotSupportedException());
    }

    private sealed class FakeSidecar : IRookNetProcess
    {
        public int HostCalls { get; private set; }

        public int JoinCalls { get; private set; }

        public bool? LastWatchParent { get; private set; }

        public bool LastReconnect { get; private set; }

        public bool LastAdmission { get; private set; }

        public int? LastHostPort { get; private set; }

        public ushort LastLocalPort { get; private set; }

        public int? LastUdpLocalPort { get; private set; }

        public string? LastTicket { get; private set; }

        public Func<
            int?,
            int?,
            string,
            IReadOnlyList<string>,
            string,
            bool,
            TimeSpan,
            bool,
            CancellationToken,
            Task<(IProcessSession Process, SidecarReady Ready)>> HostResult { get; set; } =
            (_, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("No host configured.");

        public Func<
            string,
            string,
            IReadOnlyList<string>,
            bool,
            ushort,
            int?,
            TimeSpan,
            bool,
            CancellationToken,
            Task<(IProcessSession Process, SidecarReady Ready)>> JoinResult { get; set; } =
            (_, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("No join configured.");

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
            LastHostPort = tcpPort;
            LastAdmission = admission;
            LastWatchParent = watchParent;
            return HostResult(
                tcpPort, udpPort, token, relays, controlToken, admission, lifetime, watchParent, ct);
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
            LastTicket = endpointTicket;
            LastReconnect = reconnect;
            LastLocalPort = localPort;
            LastUdpLocalPort = udpLocalPort;
            LastWatchParent = watchParent;
            return JoinResult(
                endpointTicket, token, relays, reconnect, localPort, udpLocalPort,
                lifetime, watchParent, ct);
        }
    }

    private sealed class FakeProcessSession(string id) : IProcessSession
    {
        public string Id { get; } = id;

        public int? ProcessId { get; set; }

        public bool HasExited { get; set; }

        public int? ExitCode => null;

        public string? OutputPath => null;

        public string Output { get; set; } = string.Empty;

        public int StopCalls { get; private set; }

        public Task<ProcessSessionResult> WaitAsync(CancellationToken ct = default) =>
            Task.FromResult(new ProcessSessionResult(true, true, 0, null, TimeSpan.Zero));

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            HasExited = true;
            return Task.CompletedTask;
        }

        public Task<string> ReadOutputAsync(int maxChars = 64 * 1024, CancellationToken ct = default) =>
            Task.FromResult(Output);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeProcessSessions : IProcessSessions
    {
        private readonly List<FakeProcessSession> _sessions = [];

        public void Add(FakeProcessSession session) => _sessions.Add(session);

        public Task<IProcessSession> StartAsync(
            ProcessSessionSpec spec, CancellationToken ct = default) =>
            Task.FromException<IProcessSession>(new NotSupportedException());

        public IReadOnlyList<IProcessSession> List() =>
            _sessions.Select(session => (IProcessSession)session).ToArray();

        public IProcessSession? Find(string id) =>
            _sessions.FirstOrDefault(session =>
                string.Equals(session.Id, id, StringComparison.Ordinal));
    }

    private sealed class FakeControl : INetplayControlClient
    {
        public NetplayControlList? List { get; set; }

        public int? Port { get; private set; }

        public string? Token { get; private set; }

        public Task<NetplayControlList?> ListAsync(
            int port, string token, CancellationToken ct)
        {
            Port = port;
            Token = token;
            return Task.FromResult(List);
        }

        public Task<NetplayControlResponse> CommandAsync(
            int port, string token, string command, string? guest, CancellationToken ct) =>
            Task.FromResult(new NetplayControlResponse(false, "control is not used"));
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

        public Microsoft.Extensions.Logging.ILogger Log => null!;

        public IJobs Jobs => null!;

        public IPrompt Prompt => null!;

        public IServiceProvider Services => null!;
    }

    private sealed class TempPaths : IPlatformPaths, IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "rook-netplay-exchange-" + Guid.NewGuid().ToString("N"));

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
            catch (IOException)
            {
            }
        }
    }
}
