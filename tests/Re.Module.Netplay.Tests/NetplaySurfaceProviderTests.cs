using FluentAssertions;
using Re.Module.Netplay;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform;
using Re.Product;

namespace Re.Module.Netplay.Tests;

/// <summary>The netplay surface reads local session records and process state, never exposes
/// invite codes or control tokens, and submits only reviewed host/stop forms.</summary>
public sealed class NetplaySurfaceProviderTests
{
    private static readonly IReadOnlyDictionary<string, string> NoValues =
        new Dictionary<string, string>(StringComparer.Ordinal);

    [Fact]
    public async Task ModuleRegistersTheNetplaySurfaceProvider()
    {
        using var paths = new TempPaths();
        var services = new ModuleServices();
        services.Provide<IPlatformPaths>(paths);
        await using var host = await ModuleTestHost.StartAsync(
            new NetplayModule(),
            new ModuleTestHostOptions { Services = services });

        var provider = host.Services.Find<IModuleSurfaceRegistry>()!.Snapshot()
            .Should().ContainSingle(registration =>
                registration.Provider is NetplaySurfaceProvider)
            .Which.Provider;
        provider.Should().BeAssignableTo<ISurfaceExchangeProvider>();
        var surface = await provider.ReadAsync(CancellationToken.None);

        surface.Id.Should().Be(NetplaySurfaceProvider.SurfaceId);
        surface.Mounts.Should().NotBeNull();
        surface.Mounts!.Should().ContainSingle(mount =>
            mount.Slot == SurfaceSlots.Sidebar);
        surface.Sections.SelectMany(section => section.Items).Should()
            .Contain(item => item.Id == "netplay.overview.empty");
    }

    [Fact]
    public async Task SurfaceListsAdaptersWithReviewedHostOptionsWithoutLaunchingOrSecrets()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var game = new FakeGame("eco:fake", discoveredPort: 25565);
        var games = new NetplayGameRegistry();
        games.Register(game);
        var sidecar = new FakeSidecar();
        processes.Add(new FakeProcessSession("hosted-session") { ProcessId = 4242 });
        sidecar.HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult((
            processes.Find("hosted-session")!,
            new SidecarReady(
                EndpointTicket: "endpoint" + new string('a', 128),
                EndpointId: "endpoint-id",
                LocalPort: null,
                ControlPort: 4000,
                Admission: true)));
        var operations = new NetplayOperations(
            sidecar,
            games,
            new FakeConsole(),
            store,
            processes);
        var provider = new NetplaySurfaceProvider(games, store, processes, operations);

        var surface = await provider.ReadAsync(CancellationToken.None);
        surface.Id.Should().Be(NetplaySurfaceProvider.SurfaceId);
        surface.Title.Should().Be("Netplay");
        surface.Catalog.Should().BeNull();
        surface.Sections.Select(section => section.Id).Should()
            .Equal(NetplaySurfaceProvider.OverviewSectionId, NetplaySurfaceProvider.GamesSectionId);
        var mounts = surface.Mounts!;
        mounts.Select(mount => mount.Id).Should().OnlyHaveUniqueItems();
        mounts.Should().ContainSingle(mount => mount.Slot == SurfaceSlots.Sidebar)
            .Which.Glyph.Should().NotBeNull();
        mounts.Should().NotContain(mount => mount.Slot == SurfaceSlots.GameTab);
        mounts.Should().ContainSingle(mount =>
            mount.Slot == SurfaceSlots.GameMenu
            && mount.Title == "Host session…"
            && mount.SectionId == NetplaySurfaceProvider.GamesSectionId);

        var items = Items(surface);
        items.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        items.Should().OnlyContain(item => item.Package == null);
        items.Should().Contain(item =>
            item.Id == "netplay.overview.empty"
            && item.Title == "No netplay sessions");
        items.Should().Contain(item =>
            item.Title == "eco:fake"
            && item.GameId == "eco:fake"
            && item.Subtitle!.Contains("Netplay adapter ready", StringComparison.Ordinal));
        var host = items.Should()
            .ContainSingle(item => item.Id.StartsWith("netplay.host.", StringComparison.Ordinal))
            .Subject;
        host.GameId.Should().Be("eco:fake");
        host.TargetId.Should().BeNull();
        host.Form.Should().NotBeNull();
        items.Where(item => item.GameId == "eco:fake" && item.Form is not null)
            .Select(item => item.Id)
            .Should().Equal(host.Id);
        var form = host.Form!;
        form.Submit.Should().Be(NetplaySurfaceProvider.HostSubmit);
        form.Revision!.Should().MatchRegex("^[0-9a-f]{64}$");
        form.Effects.Should().Equal(
            SurfaceFormEffects.Network,
            SurfaceFormEffects.Process,
            SurfaceFormEffects.Write);
        form.Fields.Select(field => field.Name).Should().Equal(
            NetplaySurfaceProvider.PortField,
            NetplaySurfaceProvider.UdpField,
            NetplaySurfaceProvider.LifetimeField);
        form.Fields.Select(field => field.Type).Should().Equal("int", "bool", "int");
        form.Fields.Select(field => field.Default).Should().Equal("0", "false", "120");
        form.Fields.Should().OnlyContain(field => !field.ReadOnly);

        var visible = VisibleText(surface);
        visible.Should().NotContain(paths.DataHome)
            .And.NotContain("RLPARTY1:");

        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, form.Revision!, "abc",
            "false",
            "120"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, form.Revision!, "-1",
            "false",
            "120"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, form.Revision!, "65536",
            "false",
            "120"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, form.Revision!, "0",
            "yes",
            "120"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, form.Revision!, "0",
            "false",
            "0"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, form.Revision!, "0",
            "false",
            "1441"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                new SurfaceFormRequest(
                    surface.Id,
                    host.Id,
                    form.Revision!,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [NetplaySurfaceProvider.PortField] = "0",
                        [NetplaySurfaceProvider.UdpField] = "false",
                    }),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(
                    "other.surface",
                    host,
                    form.Revision!,
                    "0",
            "false",
            "30"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == SurfaceErrorCodes.SurfaceNotFound);
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(surface.Id, host, new string('0', 64), "0",
            "false",
            "30"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.stale-revision");

        sidecar.HostCalls.Should().Be(0, "invalid or stale forms never start a sidecar");
        game.DiscoverCalls.Should().Be(0);
        store.List().Should().BeEmpty();

        await provider.SubmitAsync(
            HostRequest(surface.Id, host, form.Revision!, "0",
            "false",
            "30"),
            CancellationToken.None);

        sidecar.HostCalls.Should().Be(1);
        sidecar.LastWatchParent.Should().BeFalse("hosting from the GUI must be a background session");
        sidecar.LastAdmission.Should().BeFalse(
            "desktop hosting never enables admission without a guest approval UI");
        sidecar.LastHostPort.Should().Be(25565);
        game.DiscoverCalls.Should().Be(1);
        game.LaunchCalls.Should().Be(0, "hosting never launches the game");
        var record = store.List().Should().ContainSingle().Subject;
        record.Role.Should().Be("host");
        record.GameId.Should().Be("eco:fake");
        record.Code.Should().StartWith("RLPARTY1:");
        record.ControlToken.Should().NotBeNullOrWhiteSpace();

        var after = await provider.ReadAsync(CancellationToken.None);
        var afterItems = Items(after);
        afterItems.Should().Contain(item =>
            item.Id.StartsWith("netplay.session.", StringComparison.Ordinal)
            && item.Subtitle!.Contains("eco:fake", StringComparison.Ordinal));
        afterItems.Should().Contain(item =>
            item.Id.StartsWith("netplay.stop.", StringComparison.Ordinal)
            && item.Form != null);
        var afterStop = afterItems.Should()
            .ContainSingle(item => item.Id.StartsWith("netplay.stop.", StringComparison.Ordinal))
            .Subject;
        afterStop.TargetId.Should().BeNull();
        afterItems.Where(item => item.GameId == "eco:fake" && item.Form is not null)
            .Select(item => item.Id)
            .First().Should().Be(host.Id);
        var afterText = VisibleText(after);
        afterText.Should().NotContain(record.Code!)
            .And.NotContain("RLPARTY1:")
            .And.NotContain(record.ControlToken!)
            .And.NotContain(paths.DataHome);
    }

    [Fact]
    public async Task HostRefusesWhenNoAdapterIsPresentOrTheAdapterCannotFindAWorld()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var games = new NetplayGameRegistry();
        var game = new FakeGame("eco:fake", discoveredPort: null);
        games.Register(game);
        var sidecar = new FakeSidecar();
        processes.Add(new FakeProcessSession("hosted-session"));
        sidecar.HostResult = (_, _, _, _, _, _, _, _) => Task.FromResult((
            processes.Find("hosted-session")!,
            new SidecarReady("endpoint" + new string('a', 128), "endpoint-id", null)));
        var operations = new NetplayOperations(
            sidecar,
            games,
            new FakeConsole(),
            store,
            processes);
        var provider = new NetplaySurfaceProvider(games, store, processes, operations);
        var surface = await provider.ReadAsync(CancellationToken.None);
        var host = Items(surface).Should()
            .ContainSingle(item => item.Id.StartsWith("netplay.host.", StringComparison.Ordinal))
            .Subject;
        var form = host.Form!;

        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(
                    surface.Id,
                    host,
                    form.Revision!,
                    "0",
            "false",
            "120"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "netplay.no-host-world");
        sidecar.HostCalls.Should().Be(0);
        store.List().Should().BeEmpty();

        games.Remove("eco:fake");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                HostRequest(
                    surface.Id,
                    host,
                    form.Revision!,
                    "0",
            "false",
            "120"),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.item-not-found");
        sidecar.HostCalls.Should().Be(0);
    }

    [Fact]
    public async Task StopStopsALiveSidecarRemovesTheRecordAndRefusesStaleForms()
    {
        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var processes = new FakeProcessSessions();
        var live = new FakeProcessSession("live-session") { ProcessId = 4242 };
        processes.Add(live);
        var now = DateTimeOffset.UtcNow;
        store.Write(new PartySessionRecord(
            SessionId: "0123456789abcdef",
            Role: "host",
            OperationId: "party:0123456789abcdef",
            GameId: "eco:fake",
            Code: "RLPARTY1:SUPER-SECRET-INVITE-CODE",
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: now.AddMinutes(-5),
            ExpiresAt: now.AddHours(1),
            Status: "running",
            Error: null,
            ProcessSessionId: "live-session",
            ProcessId: 4242,
            ControlPort: 5000,
            ControlToken: "secret-control-token"));
        var games = new NetplayGameRegistry();
        games.Register(new FakeGame("eco:fake", discoveredPort: 25565));
        var sidecar = new FakeSidecar();
        var operations = new NetplayOperations(
            sidecar,
            games,
            new FakeConsole(),
            store,
            processes,
            control: new NoControlClient());
        var provider = new NetplaySurfaceProvider(games, store, processes, operations);

        var surface = await provider.ReadAsync(CancellationToken.None);
        var items = Items(surface);
        items.Should().Contain(item =>
            item.Id == "netplay.overview.summary"
            && item.Subtitle == "1 running · 1 remembered");
        var session = items.Should()
            .ContainSingle(item => item.Id.StartsWith("netplay.session.", StringComparison.Ordinal))
            .Subject;
        session.Title.Should().Contain("Host session");
        session.Subtitle!.Should().Contain("eco:fake")
            .And.Contain("running")
            .And.Contain("port 25565");
        var stop = items.Should()
            .ContainSingle(item => item.Id.StartsWith("netplay.stop.", StringComparison.Ordinal))
            .Subject;
        stop.Form.Should().NotBeNull();
        var stopForm = stop.Form!;
        stopForm.Submit.Should().Be(NetplaySurfaceProvider.StopSubmit);
        stopForm.Fields.Should().BeEmpty();
        stopForm.Revision!.Should().MatchRegex("^[0-9a-f]{64}$");
        stopForm.Effects.Should().Equal(SurfaceFormEffects.Delete, SurfaceFormEffects.Process);
        var visible = VisibleText(surface);
        visible.Should().NotContain("RLPARTY1:")
            .And.NotContain("SUPER-SECRET-INVITE-CODE")
            .And.NotContain("secret-control-token")
            .And.NotContain(paths.DataHome);

        await FluentActions.Awaiting(() => provider.SubmitAsync(
                new SurfaceFormRequest(
                    surface.Id,
                    stop.Id,
                    stopForm.Revision!,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["unexpected"] = "value",
                    }),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.invalid-values");
        await FluentActions.Awaiting(() => provider.SubmitAsync(
                new SurfaceFormRequest(
                    surface.Id,
                    stop.Id,
                    new string('0', 64),
                    NoValues),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.stale-revision");
        live.StopCalls.Should().Be(0);
        store.List().Should().ContainSingle();

        await provider.SubmitAsync(
            new SurfaceFormRequest(surface.Id, stop.Id, stopForm.Revision!, NoValues),
            CancellationToken.None);
        live.StopCalls.Should().BeGreaterThan(0);
        store.List().Should().BeEmpty();

        await FluentActions.Awaiting(() => provider.SubmitAsync(
                new SurfaceFormRequest(surface.Id, stop.Id, stopForm.Revision!, NoValues),
                CancellationToken.None))
            .Should().ThrowAsync<SurfaceEditException>()
            .Where(exception => exception.Code == "surface.item-not-found");

        var dead = new FakeProcessSession("dead-session") { HasExited = true };
        processes.Add(dead);
        store.Write(new PartySessionRecord(
            SessionId: "fedcba9876543210",
            Role: "join",
            OperationId: "party:fedcba9876543210",
            GameId: "eco:fake",
            Code: null,
            Address: "127.0.0.1:54321",
            Port: 54321,
            UdpPort: null,
            StartedAt: now.AddMinutes(-20),
            ExpiresAt: now.AddMinutes(-5),
            Status: "running",
            Error: null,
            ProcessSessionId: "dead-session",
            ProcessId: 9999));
        var staleSurface = await provider.ReadAsync(CancellationToken.None);
        var staleItems = Items(staleSurface);
        staleItems.Should().Contain(item =>
            item.Subtitle != null
            && item.Subtitle.Contains("not running", StringComparison.Ordinal)
            && item.Subtitle.Contains("127.0.0.1:54321", StringComparison.Ordinal));
        var clear = staleItems.Should()
            .ContainSingle(item => item.Id.StartsWith("netplay.stop.", StringComparison.Ordinal))
            .Subject;
        var clearForm = clear.Form!;
        clearForm.Submit.Should().Be(NetplaySurfaceProvider.ClearSubmit);
        clearForm.Effects.Should().Equal(SurfaceFormEffects.Delete);
        await provider.SubmitAsync(
            new SurfaceFormRequest(staleSurface.Id, clear.Id, clearForm.Revision!, NoValues),
            CancellationToken.None);
        dead.StopCalls.Should().Be(0, "a dead sidecar has no process left to stop");
        store.List().Should().BeEmpty();
    }

    [Fact]
    public async Task SurfaceUnavailableStoreAndNonCanonicalSessionGameIdsStayTruthful()
    {
        var games = new NetplayGameRegistry();
        games.Register(new FakeGame("eco:fake", discoveredPort: 25565));
        var readOnly = new NetplaySurfaceProvider(games, null, null, null);
        var readOnlySurface = await readOnly.ReadAsync(CancellationToken.None);
        var readOnlyItems = Items(readOnlySurface);
        readOnlyItems.Should().Contain(item =>
            item.Id == "netplay.overview.no-store"
            && item.Title == "Session history unavailable");
        readOnlyItems.Should().Contain(item =>
            item.Title == "eco:fake"
            && item.Subtitle!.Contains("hosting unavailable", StringComparison.Ordinal));
        readOnlyItems.Should().OnlyContain(item => item.Form == null);
        readOnlySurface.Mounts!.Select(mount => mount.Slot).Should()
            .Equal([SurfaceSlots.Sidebar], "no host form is available without operations");

        using var paths = new TempPaths();
        var store = new PartySessionStore(paths);
        var now = DateTimeOffset.UtcNow;
        store.Write(new PartySessionRecord(
            SessionId: "abcdef0123456789",
            Role: "host",
            OperationId: "party:abcdef0123456789",
            GameId: "weird game/id",
            Code: "RLPARTY1:ANOTHER-SECRET",
            Address: null,
            Port: 25565,
            UdpPort: null,
            StartedAt: now,
            ExpiresAt: now.AddHours(1),
            Status: "stopped",
            Error: "previous failure"));
        var processes = new FakeProcessSessions();
        var noAdapters = new NetplayGameRegistry();
        var operations = new NetplayOperations(
            new FakeSidecar(),
            noAdapters,
            new FakeConsole(),
            store,
            processes);
        var provider = new NetplaySurfaceProvider(noAdapters, store, processes, operations);
        var surface = await provider.ReadAsync(CancellationToken.None);

        surface.Mounts!.Select(mount => mount.Slot).Should()
            .Equal(new[] { SurfaceSlots.Sidebar }, "no canonical game item exists for game tabs");
        var items = Items(surface);
        items.Should().Contain(item =>
            item.Id == "netplay.games.empty" || item.Id.StartsWith("netplay.game.", StringComparison.Ordinal));
        items.Should().OnlyContain(item => item.GameId == null);
        items.Should().Contain(item =>
            item.Subtitle != null
            && item.Subtitle.Contains("failed", StringComparison.Ordinal)
            && item.Title.Contains("abcdef01", StringComparison.Ordinal));
        VisibleText(surface).Should().NotContain("ANOTHER-SECRET")
            .And.NotContain("RLPARTY1:");
    }

    private static SurfaceFormRequest HostRequest(
        string surfaceId,
        SurfaceItem item,
        string? revision,
        string port,
        string udp,
        string lifetime) =>
        new(
            surfaceId,
            item.Id,
            revision!,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [NetplaySurfaceProvider.PortField] = port,
                [NetplaySurfaceProvider.UdpField] = udp,
                [NetplaySurfaceProvider.LifetimeField] = lifetime,
            });

    private static SurfaceItem[] Items(ModuleSurface surface) =>
        surface.Sections.SelectMany(section => section.Items).ToArray();

    private static string VisibleText(ModuleSurface surface) =>
        string.Join(
            " ",
            Items(surface).SelectMany(item => new[]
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

    private sealed class FakeGame(string id, int? discoveredPort) : INetplayGame
    {
        public string GameId { get; } = id;

        public int DiscoverCalls { get; private set; }

        public int LaunchCalls { get; private set; }

        public Task<NetplayHostEndpoint?> DiscoverHostAsync(CancellationToken ct)
        {
            DiscoverCalls++;
            return Task.FromResult(
                discoveredPort is { } port ? new NetplayHostEndpoint(port) : null);
        }

        public Task<NetplayJoinResult> LaunchJoinAsync(
            string? instance,
            string host,
            int port,
            Re.Abi.IExecutionContext context,
            CancellationToken ct)
        {
            LaunchCalls++;
            return Task.FromResult(new NetplayJoinResult(true));
        }
    }

    private sealed class FakeSidecar : IRookNetProcess
    {
        public int HostCalls { get; private set; }

        public int? LastHostPort { get; private set; }

        public bool LastAdmission { get; private set; }

        public bool? LastWatchParent { get; private set; }

        public Func<
            int?,
            int?,
            string,
            IReadOnlyList<string>,
            string,
            bool,
            TimeSpan,
            CancellationToken,
            Task<(IProcessSession Process, SidecarReady Ready)>> HostResult { get; set; } =
            (_, _, _, _, _, _, _, _) => throw new InvalidOperationException("No host configured.");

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
                tcpPort, udpPort, token, relays, controlToken, admission, lifetime, ct);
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
            CancellationToken ct) =>
            throw new NotSupportedException("The netplay surface never joins a remote party.");
    }

    private sealed class FakeProcessSession : IProcessSession
    {
        public FakeProcessSession(string id) => Id = id;

        public string Id { get; }

        public int? ProcessId { get; set; }

        public bool HasExited { get; set; }

        public int? ExitCode => null;

        public string? OutputPath => null;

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
            Task.FromResult(string.Empty);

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

    private sealed class FakeConsole : INetplayConsole
    {
        public void WriteLine(string text)
        {
        }
    }

    private sealed class NoControlClient : INetplayControlClient
    {
        public Task<NetplayControlList?> ListAsync(
            int port, string token, CancellationToken ct) =>
            Task.FromResult<NetplayControlList?>(null);

        public Task<NetplayControlResponse> CommandAsync(
            int port, string token, string command, string? guest, CancellationToken ct) =>
            Task.FromResult(new NetplayControlResponse(false, "control is not used"));
    }

    private sealed class TempPaths : IPlatformPaths, IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "rook-netplay-surface-" + Guid.NewGuid().ToString("N"));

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
