using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Re.Abi;
using Re.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Re.Module.Sdk;
using Re.Product;
using Re.Testing;

namespace Re.Module.Discord.Tests;

public sealed class DiscordFrameCodecTests
{
    [Fact]
    public async Task EncodeAndRead_RoundTripsThePayload()
    {
        var payload = Encoding.UTF8.GetBytes("""{"v":1}""");
        var transport = new MemoryTransport(DiscordFrameCodec.Encode(0, payload));

        var frame = await DiscordFrameCodec.ReadAsync(transport, default);

        frame.Opcode.Should().Be(0);
        frame.Payload.Should().Equal(payload);
    }

    [Fact]
    public void Encode_WritesLittleEndianHeader()
    {
        var encoded = DiscordFrameCodec.Encode(1, [1, 2, 3]);

        BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(0, 4)).Should().Be(1);
        BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(4, 4)).Should().Be(3);
        encoded[8..].Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Read_RejectsAnOversizedLengthBeforeAllocating()
    {
        var header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(
            header.AsSpan(4, 4), DiscordFrameCodec.MaximumPayloadLength + 1);
        var transport = new MemoryTransport(header);

        var act = async () => await DiscordFrameCodec.ReadAsync(transport, default);

        await act.Should().ThrowAsync<InvalidDataException>();
    }
}

public sealed class DiscordPipeDiscoveryTests
{
    [Fact]
    public void UnixCandidates_StartWithTheRuntimeDirectoryAndKeepFlatpakPaths()
    {
        var environment = new FakeEnvironment();
        environment.Values["XDG_RUNTIME_DIR"] = "/run/user/1000";
        environment.Values["TMPDIR"] = "/tmp/rook-tests";

        var candidates = DiscordPipeDiscovery.Candidates(environment);

        candidates[0].Should().Be("/run/user/1000/discord-ipc-0");
        candidates.Should().Contain(
            "/run/user/1000/app/com.discordapp.Discord/discord-ipc-0");
        candidates.Should().Contain("/tmp/rook-tests/discord-ipc-0");
        candidates.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void WindowsCandidates_AreNamedPipes()
    {
        var environment = new FakeEnvironment { Windows = true };

        var candidates = DiscordPipeDiscovery.Candidates(environment);

        candidates.Should().HaveCount(10);
        candidates[0].Should().Be(@"\\?\pipe\discord-ipc-0");
    }
}

public sealed class DiscordActivityFactoryTests
{
    [Fact]
    public void RunningSession_PublishesGameInstanceAndElapsedTimer()
    {
        var session = TestSessions.Running();

        var activity = DiscordActivityFactory.Create(session, 1);

        activity.Details.Should().Be("Playing Example");
        activity.State.Should().Be("Instance: Test World");
        activity.StartedAtUnix.Should().Be(session.StartedAt.ToUnixTimeSeconds());
        activity.ProcessId.Should().Be(1);
    }

    [Fact]
    public void MissingInstance_UsesTheGenericState()
    {
        var session = TestSessions.Running(instanceName: null);

        var activity = DiscordActivityFactory.Create(session, 1);

        activity.State.Should().Be("In game");
    }

    [Fact]
    public void Idle_UsesTheLauncherStateWithoutATimer()
    {
        var activity = DiscordActivityFactory.Create(null, 77);

        activity.Should().Be(new DiscordActivity("In Rook", "Browsing the library", null, 77));
    }

    [Fact]
    public void PartyInvite_MatchesAcrossTheEcoAlias()
    {
        var invite = new ActivePartyInvite(
            "session-1", "example", "RLPARTY1:test", DateTimeOffset.UtcNow.AddHours(1),
            PartySize: 1, PartyMax: 4);

        var activity = DiscordActivityFactory.Create(
            TestSessions.Running() with { GameId = "eco:example" },
            1,
            invite);

        activity.PartyId.Should().Be("session-1");
        activity.JoinSecret.Should().Be("RLPARTY1:test");
        DiscordActivityFactory.GameIdsMatch("eco:example", "example").Should().BeTrue();
        DiscordActivityFactory.GameIdsMatch("example", "ECO:EXAMPLE").Should().BeTrue();
        DiscordActivityFactory.GameIdsMatch("Example", "ECO:EXAMPLE").Should().BeTrue();
        DiscordActivityFactory.GameIdsMatch("eco:example", "ECO:EXAMPLE").Should().BeTrue();
        DiscordActivityFactory.GameIdsMatch("eco:example", "other").Should().BeFalse();
        DiscordActivityFactory.GameIdsMatch("eco:example", "eco:other").Should().BeFalse();
    }

    [Fact]
    public void LongNames_AreTruncatedToDiscordsFieldLimit()
    {
        var session = TestSessions.Running(gameName: new string('x', 200));

        var activity = DiscordActivityFactory.Create(session, 1);

        activity.Details.Length.Should().Be(DiscordActivityFactory.MaximumFieldLength);
        activity.Details.Should().EndWith("…");
    }
}

public sealed class DiscordSettingsStoreTests
{
    [Fact]
    public async Task EnvironmentClientId_IsReportedAsTheEffectiveId()
    {
        var options = TestOptions.Create(
            ("RL_DISCORD_CLIENT_ID", "123456789012345678"));
        var store = new DiscordSettingsStore(new InMemoryStore(), options);

        var settings = await store.ReadAsync(default);

        settings.Enabled.Should().BeFalse();
        settings.ClientId.Should().Be("123456789012345678");
    }

    [Fact]
    public async Task DisabledEnvironment_OverridesAStoredOptIn()
    {
        var options = TestOptions.Create(
            ("RL_DISCORD_CLIENT_ID", "123456789012345678"),
            ("RL_DISCORD_ENABLED", "0"));
        var backing = new InMemoryStore();
        var store = new DiscordSettingsStore(backing, options);
        await store.WriteAsync(true, "123456789012345678", default);

        var settings = await store.ReadAsync(default);

        settings.Enabled.Should().BeFalse();
        settings.ClientId.Should().Be("123456789012345678");
    }

    [Fact]
    public async Task StoredOptOut_StaysOffWhenAnEnvironmentClientIdExists()
    {
        var options = TestOptions.Create(
            ("RL_DISCORD_CLIENT_ID", "123456789012345678"));
        var store = new DiscordSettingsStore(new InMemoryStore(), options);
        await store.WriteAsync(false, null, default);

        var settings = await store.ReadAsync(default);

        settings.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidEnvironmentClientId_IsNotUsed()
    {
        var options = TestOptions.Create(
            ("RL_DISCORD_CLIENT_ID", "not-a-snowflake"));
        var store = new DiscordSettingsStore(new InMemoryStore(), options);

        var settings = await store.ReadAsync(default);

        settings.ClientId.Should().Be(DiscordDefaults.ClientId);
        settings.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task WriteAndRead_RoundTripsTheOptIn()
    {
        var store = new DiscordSettingsStore(new InMemoryStore(), TestOptions.Create());

        await store.WriteAsync(true, "123456789012345678", default);
        var settings = await store.ReadAsync(default);

        settings.Should().Be(new DiscordSettings(
            true, "123456789012345678", DiscordGameModes.Auto));
    }
}

public sealed class DiscordPresenceServiceTests
{
    [Fact]
    public async Task Tick_PublishesTheCurrentSessionAndRecordsState()
    {
        var (service, ipc, store) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678");

        await service.TickAsync(default);

        ipc.ConnectCount.Should().Be(1);
        ipc.Activities.Should().ContainSingle();
        ipc.Activities[0]!.Details.Should().Be("Playing Example");
        var state = await new DiscordStateStore(store).ReadAsync(default);
        state!.Connected.Should().BeTrue();
        state.Details.Should().Be("Playing Example");
    }

    [Fact]
    public async Task DisabledTicksDoNotReplaceLastObservation()
    {
        var (service, _, store) = CreateService(current: null);
        var states = new DiscordStateStore(store);
        await service.TickAsync(default);
        var baseline = (await states.ReadAsync(default))! with { UpdatedAt = DateTimeOffset.UnixEpoch };
        await states.WriteAsync(baseline, default);

        await service.TickAsync(default);

        (await states.ReadAsync(default)).Should().Be(baseline);
    }

    [Fact]
    public async Task JoinOptInPublishesPartyAndSecret()
    {
        var parties = new PartyInviteRegistry();
        parties.AddSource(new FakePartySource(new ActivePartyInvite(
            "session-1", "eco:example", "RLPARTY1:test", DateTimeOffset.UtcNow.AddHours(1),
            PartySize: 1, PartyMax: 4)));
        var (service, ipc, _) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678",
            parties: parties);

        await service.SetJoinEnabledAsync(true, default);
        await service.TickAsync(default);

        var activity = ipc.Activities.Should().ContainSingle(value => value != null).Subject!;
        activity.PartyId.Should().Be("session-1");
        activity.PartySize.Should().Be(1);
        activity.PartyMax.Should().Be(4);
        activity.JoinSecret.Should().Be("RLPARTY1:test");
    }

    [Fact]
    public async Task JoinOptInPublishesPartyAndSecretAcrossTheEcoAlias()
    {
        var parties = new PartyInviteRegistry();
        parties.AddSource(new FakePartySource(new ActivePartyInvite(
            "session-1", "example", "RLPARTY1:alias", DateTimeOffset.UtcNow.AddHours(1),
            PartySize: 1, PartyMax: 4)));
        var (service, ipc, _) = CreateService(
            current: TestSessions.Running() with { GameId = "eco:example" },
            clientId: "123456789012345678",
            parties: parties);

        await service.SetJoinEnabledAsync(true, default);
        await service.TickAsync(default);

        var activity = ipc.Activities.Should().ContainSingle(value => value != null).Subject!;
        activity.PartyId.Should().Be("session-1");
        activity.JoinSecret.Should().Be("RLPARTY1:alias");
    }

    [Fact]
    public async Task JoinSecretRequiresExplicitConsentAndUsesThePartyJoiner()
    {
        var parties = new PartyInviteRegistry();
        var joiner = new FakePartyJoiner();
        parties.AddJoiner(joiner);
        var (service, ipc, store) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678",
            parties: parties);
        await service.SetJoinEnabledAsync(true, default);
        await service.TickAsync(default);

        ipc.RaiseJoin(new DiscordJoinRequest("RLPARTY1:secret", Request: false));
        DiscordPendingJoinRecord? pending = null;
        for (var attempt = 0; attempt < 50 && pending is null; attempt++)
        {
            pending = await new DiscordPendingJoinStore(store).ReadAsync(default);
            if (pending is null)
                await Task.Delay(10);
        }
        pending!.Code.Should().Be("RLPARTY1:secret");

        var refused = await service.JoinAsync(
            new DiscordJoinInput(), TestContext(), default);
        refused.Succeeded.Should().BeFalse();
        refused.Error!.Code.Should().Be("discord.join-consent");
        joiner.LastCode.Should().BeNull();

        var joined = await service.JoinAsync(
            new DiscordJoinInput(Yes: true), TestContext(), default);
        joined.Succeeded.Should().BeTrue();
        joiner.LastCode.Should().Be("RLPARTY1:secret");
        (await new DiscordPendingJoinStore(store).ReadAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task JoinRequestWithoutSecretIsNotGuessed()
    {
        var (service, ipc, store) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678");
        await service.SetJoinEnabledAsync(true, default);
        await service.TickAsync(default);
        ipc.RaiseJoin(new DiscordJoinRequest(null, Request: true));

        DiscordPendingJoinRecord? pending = null;
        for (var attempt = 0; attempt < 50 && pending is null; attempt++)
        {
            pending = await new DiscordPendingJoinStore(store).ReadAsync(default);
            if (pending is null)
                await Task.Delay(10);
        }
        pending!.Code.Should().BeNull();
        pending.Error.Should().Contain("without a secret");
        var result = await service.JoinAsync(new DiscordJoinInput(Yes: true), TestContext(), default);
        result.Error!.Code.Should().Be("discord.join-none");
    }

    [Fact]
    public async Task DaemonMode_StartsThePublisherLoop()
    {
        var (service, ipc, _) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678",
            daemon: true);

        await service.StartAsync(NullLogger.Instance, default);
        for (var attempt = 0; attempt < 50 && ipc.ConnectCount == 0; attempt++)
            await Task.Delay(10);
        await service.StopAsync();

        ipc.ConnectCount.Should().Be(1);
        ipc.Activities.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Tick_WithoutAnOptIn_DoesNotConnect()
    {
        var (service, ipc, _) = CreateService(current: TestSessions.Running());

        await service.TickAsync(default);

        ipc.ConnectCount.Should().Be(0);
    }

    [Fact]
    public async Task Tick_WhenIdle_PublishesBrowsingActivity()
    {
        var (service, ipc, _) = CreateService(
            current: null,
            clientId: "123456789012345678");

        await service.TickAsync(default);

        ipc.Activities.Should().ContainSingle();
        ipc.Activities[0]!.Details.Should().Be("In Rook");
        ipc.Activities[0]!.State.Should().Be("Browsing the library");
    }

    [Fact]
    public async Task Tick_WhenConnectionFails_RecordsAnActionableError()
    {
        var ipcFailure = new DiscordUnavailableException("Discord is not running.");
        var (service, _, store) = CreateService(
            current: null,
            clientId: "123456789012345678",
            ipc: new FakeDiscordIpc { ConnectFailure = ipcFailure });

        await service.TickAsync(default);

        var state = await new DiscordStateStore(store).ReadAsync(default);
        state!.Connected.Should().BeFalse();
        state.Error.Should().Contain("Discord is not running.");
    }

    [Fact]
    public async Task Disable_ClearsTheActivityAndWritesTheOptOut()
    {
        var (service, ipc, store) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678");
        await service.TickAsync(default);

        var result = await service.DisableAsync(default);

        result.Succeeded.Should().BeTrue();
        ipc.Activities.Should().HaveCount(2);
        ipc.Activities[^1].Should().BeNull();
        var settings = await new DiscordSettingsStore(store, TestOptions.Create())
            .ReadAsync(default);
        settings.Enabled.Should().BeFalse();
        settings.ClientId.Should().Be("123456789012345678");
        var status = await service.StatusAsync(default);
        status.DaemonRunning.Should().BeFalse();
    }


    [Fact]
    public async Task OneShotStop_DoesNotClobberTheDaemonState()
    {
        var (service, _, store) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678");

        await service.StopAsync();

        var state = await new DiscordStateStore(store).ReadAsync(default);
        state.Should().BeNull();
    }

    [Fact]
    public async Task Status_ReportsTheFreshDaemonObservation()
    {
        var (service, _, _) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678");
        await service.TickAsync(default);

        var status = await service.StatusAsync(default);

        status.DaemonRunning.Should().BeTrue();
        status.Connected.Should().BeTrue();
        status.Activity.Should().Be("Playing Example - Instance: Test World");
    }

    [Fact]
    public async Task Enable_RejectsAnInvalidClientId()
    {
        var (service, _, _) = CreateService(current: null);

        var result = await service.EnableAsync("not-a-number", default);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("discord.client-id-invalid");
    }

    [Fact]
    public async Task Enable_WithoutAnId_UsesTheBuiltInApplicationId()
    {
        var (service, _, _) = CreateService(current: null);

        var result = await service.EnableAsync(null, default);

        result.Succeeded.Should().BeTrue();
        result.Fields.Should().Contain(field =>
            field.Label == "Client id" && field.Value == DiscordDefaults.ClientId);
    }


    [Fact]
    public async Task AutoMode_SkipsANativeGameActivity()
    {
        var (service, ipc, store) = CreateService(
            current: TestSessions.Running(nativeRichPresence: true),
            clientId: "123456789012345678");

        await service.TickAsync(default);

        ipc.Activities.Should().BeEmpty();
        var state = await new DiscordStateStore(store).ReadAsync(default);
        state!.GameId.Should().Be("eco:example");
        state.GameMode.Should().Be(DiscordGameModes.Auto);
    }

    [Fact]
    public async Task RookOverride_PublishesANativeGame()
    {
        var (service, ipc, _) = CreateService(
            current: TestSessions.Running(nativeRichPresence: true),
            clientId: "123456789012345678",
            gameMode: DiscordGameModes.Rook);

        await service.TickAsync(default);

        ipc.Activities.Should().ContainSingle(activity => activity != null);
        ipc.Activities[0]!.Details.Should().Be("Playing Example");
    }

    [Fact]
    public async Task NativeOverride_SkipsAGameWithoutTheFlag()
    {
        var (service, ipc, _) = CreateService(
            current: TestSessions.Running(),
            clientId: "123456789012345678",
            gameMode: DiscordGameModes.Native);

        await service.TickAsync(default);

        ipc.Activities.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchingFromIdleToANativeGame_ClearsTheRookActivity()
    {
        var (service, ipc, _) = CreateService(
            current: null,
            clientId: "123456789012345678");
        await service.TickAsync(default);
        ipc.Activities.Should().ContainSingle(activity => activity != null);

        ((FakePlayStats)serviceStats).Current = TestSessions.Running(nativeRichPresence: true);
        await service.TickAsync(default);

        ipc.Activities.Should().HaveCount(2);
        ipc.Activities[^1].Should().BeNull();
    }

    [Fact]
    public async Task GameModeStore_RoundTripsOverrides()
    {
        var store = new DiscordGameModeStore(new InMemoryStore());

        await store.WriteAsync("eco:example", DiscordGameModes.Native, default);
        var modes = await store.ReadAsync(default);
        modes["eco:example"].Should().Be(DiscordGameModes.Native);

        await store.WriteAsync("eco:example", null, default);
        (await store.ReadAsync(default)).Should().BeEmpty();
    }


    [Fact]
    public async Task DefaultGameMode_ComesFromTheDeploymentSetting()
    {
        var options = TestOptions.Create(("RL_DISCORD_GAME_ACTIVITY", "native"));
        var store = new DiscordSettingsStore(new InMemoryStore(), options);

        var settings = await store.ReadAsync(default);

        settings.DefaultGameMode.Should().Be(DiscordGameModes.Native);
    }

    [Fact]
    public async Task InvalidGameMode_IsRefusedAndNotStored()
    {
        var (service, _, _) = CreateService(current: null);

        var result = await service.SetGameModeAsync("eco:example", "sometimes", false, default);

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("discord.game-mode-invalid");
    }

    [Fact]
    public async Task GameModeCommands_ListAndClearOverrides()
    {
        var (service, _, _) = CreateService(current: null);
        await service.SetGameModeAsync("eco:example", DiscordGameModes.Native, false, default);

        var listed = await service.ListGameModesAsync(default);
        listed.Fields.Should().Contain(field =>
            field.Label == "eco:example" && field.Value == DiscordGameModes.Native);

        var cleared = await service.SetGameModeAsync("eco:example", null, true, default);
        cleared.Fields.Should().Contain(field =>
            field.Label == "Mode" && field.Value == "default");
        var after = await service.ListGameModesAsync(default);
        after.Fields.Should().Contain(field =>
            field.Label == "Overrides" && field.Value == "none");
    }
    private static object serviceStats = null!;

    private static (DiscordPresenceService Service, FakeDiscordIpc Ipc, InMemoryStore Store)
        CreateService(
            PlaySession? current,
            string? clientId = null,
            FakeDiscordIpc? ipc = null,
            bool daemon = false,
            string? gameMode = null,
            PartyInviteRegistry? parties = null)
    {
        var store = new InMemoryStore();
        var environment = new FakeEnvironment();
        var options = new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal))
        {
            IsDaemon = daemon,
        }.WithSettings(
        [
            "RL_DISCORD_CLIENT_ID",
            "RELIB_DISCORD_CLIENT_ID",
            "RL_DISCORD_ENABLED",
            "RL_DISCORD_GAME_ACTIVITY",
            "RL_DISCORD_JOIN",
        ]);
        if (clientId is not null)
        {
            var settings = new DiscordSettingsStore(store, options);
            settings.WriteAsync(true, clientId, default).GetAwaiter().GetResult();
        }
        var fakeIpc = ipc ?? new FakeDiscordIpc();
        var gameModes = new DiscordGameModeStore(store);
        if (gameMode is not null)
            gameModes.WriteAsync("eco:example", gameMode, default).GetAwaiter().GetResult();
        var stats = new FakePlayStats { Current = current };
        serviceStats = stats;
        var service = new DiscordPresenceService(
            new DiscordSettingsStore(store, options),
            gameModes,
            new DiscordStateStore(store),
            stats,
            options,
            environment,
            TimeProvider.System,
            () => fakeIpc,
            new DiscordPendingJoinStore(store),
            parties);
        return (service, fakeIpc, store);
    }

    private static IExecutionContext TestContext() => new NoContext();

    private sealed class FakePartySource(ActivePartyInvite invite) : IPartyInviteSource
    {
        public string SourceId => "fake";

        public Task<ActivePartyInvite?> CurrentAsync(CancellationToken ct = default) =>
            Task.FromResult<ActivePartyInvite?>(invite);
    }

    private sealed class FakePartyJoiner : IPartyJoinService
    {
        public string SourceId => "fake";

        public string? LastCode { get; private set; }

        public Task<ProductCommandResult> JoinAsync(
            string code,
            bool launch,
            string? instance,
            bool confirmed,
            IExecutionContext context,
            CancellationToken ct = default)
        {
            LastCode = code;
            return Task.FromResult(ProductCommandResult.Success("Joined", code));
        }
    }

    private sealed class NoContext : IExecutionContext
    {
        public PluginId Caller => new("re.discord.tests");
        public Microsoft.Extensions.Logging.ILogger Log =>
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public IJobs Jobs { get; } = new Re.Testing.InMemoryJobs();
        public IPrompt Prompt => throw new NotSupportedException();
        public IServiceProvider Services { get; } = new NoServices();

        private sealed class NoServices : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }
}

public sealed class DiscordIpcClientTests
{
    [Fact]
    public async Task HandshakeAndSetActivity_UseTheLocalRpcEnvelope()
    {
        var ready = DiscordFrameCodec.Encode(
            DiscordOpcodes.Frame,
            Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"READY"}"""));
        var transport = new MemoryTransport(ready) { BlockOnEnd = true };
        var client = new DiscordIpcClient(() => transport);

        await client.ConnectAsync("123456789012345678", default);
        await client.SetActivityAsync(
            new DiscordActivity("Playing Example", "In game", 1700000000, 4242), default);
        await client.DisposeAsync();

        var written = transport.Written;
        var replay = new MemoryTransport(written);
        var handshake = await DiscordFrameCodec.ReadAsync(replay, default);
        var activity = await DiscordFrameCodec.ReadAsync(replay, default);

        handshake.Opcode.Should().Be(DiscordOpcodes.Handshake);
        Encoding.UTF8.GetString(handshake.Payload).Should()
            .Contain("\"client_id\":\"123456789012345678\"");
        activity.Opcode.Should().Be(DiscordOpcodes.Frame);
        var json = Encoding.UTF8.GetString(activity.Payload);
        json.Should().Contain("\"cmd\":\"SET_ACTIVITY\"");
        json.Should().Contain("\"pid\":4242");
        json.Should().Contain("\"details\":\"Playing Example\"");
        json.Should().Contain("\"start\":1700000000");
    }




    [Fact]
    public async Task JoinSecretIsPublishedAndJoinEventsAreRouted()
    {
        var ready = DiscordFrameCodec.Encode(
            DiscordOpcodes.Frame,
            Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"READY"}"""));
        var join = DiscordFrameCodec.Encode(
            DiscordOpcodes.Frame,
            Encoding.UTF8.GetBytes(
                """{"cmd":"DISPATCH","evt":"ACTIVITY_JOIN","data":{"secret":"RLPARTY1:test"}}"""));
        var transport = new MemoryTransport([.. ready, .. join]) { BlockOnEnd = true };
        var client = new DiscordIpcClient(() => transport);
        var received = new TaskCompletionSource<DiscordJoinRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.JoinRequested += request => received.TrySetResult(request);

        await client.ConnectAsync("123456789012345678", default);
        await client.SetActivityAsync(
            new DiscordActivity(
                "Playing Example", "In game", 1700000000, 4242,
                PartyId: "session-1", PartySize: 1, PartyMax: 4,
                JoinSecret: "RLPARTY1:test"), default);
        var request = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await client.DisposeAsync();

        request.Secret.Should().Be("RLPARTY1:test");
        request.Request.Should().BeFalse();
        var written = new MemoryTransport(transport.Written);
        _ = await DiscordFrameCodec.ReadAsync(written, default);
        var activity = await DiscordFrameCodec.ReadAsync(written, default);
        var json = Encoding.UTF8.GetString(activity.Payload);
        json.Should().Contain("\"party\"");
        json.Should().Contain("\"size\":[1,4]");
        json.Should().Contain("\"secrets\"");
        json.Should().Contain("\"join\":\"RLPARTY1:test\"");
    }

    [Fact]
    public async Task PipeTransport_ConnectsToTheDiscoveredUnixSocket()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(
            Path.GetTempPath(), "rook-discord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var endpoint = Path.Combine(root, "discord-ipc-0");
        using var listener = new Socket(
            AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(endpoint));
        listener.Listen(1);

        var observed = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptAsync();
            await using var network = new NetworkStream(accepted, ownsSocket: true);
            var transport = new StreamTransport(network);
            var handshake = await DiscordFrameCodec.ReadAsync(transport, default);
            handshake.Opcode.Should().Be(DiscordOpcodes.Handshake);
            await transport.WriteAsync(
                DiscordFrameCodec.Encode(
                    DiscordOpcodes.Frame,
                    Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"READY"}""")),
                default);
            var frame = await DiscordFrameCodec.ReadAsync(transport, default);
            var json = Encoding.UTF8.GetString(frame.Payload);
            observed.TrySetResult(json);
            await transport.WriteAsync(
                DiscordFrameCodec.Encode(
                    DiscordOpcodes.Frame,
                    Encoding.UTF8.GetBytes("""{"cmd":"SET_ACTIVITY","data":null}""")),
                default);
        });

        var environment = new FakeEnvironment();
        environment.Values["XDG_RUNTIME_DIR"] = root;
        var client = new DiscordIpcClient(() => new DiscordPipeTransport(environment));
        try
        {
            await client.ConnectAsync("123456789012345678", default);
            await client.SetActivityAsync(
                new DiscordActivity("Playing Example", "In game", 1700000000, 99), default);
            var json = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            json.Should().Contain("\"cmd\":\"SET_ACTIVITY\"");
            json.Should().Contain("\"details\":\"Playing Example\"");
        }
        finally
        {
            await client.DisposeAsync();
            listener.Dispose();
            Directory.Delete(root, recursive: true);
        }
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Reader_AnswersDiscordPingWithPong()
    {
        var ready = DiscordFrameCodec.Encode(
            DiscordOpcodes.Frame,
            Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"READY"}"""));
        var ping = DiscordFrameCodec.Encode(DiscordOpcodes.Ping, [1, 2, 3]);
        var transport = new MemoryTransport([.. ready, .. ping]) { BlockOnEnd = true };
        var client = new DiscordIpcClient(() => transport);

        await client.ConnectAsync("123456789012345678", default);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (transport.Written.Length >= ready.Length + DiscordFrameCodec.HeaderLength + 3)
                break;
            await Task.Delay(10);
        }
        await client.DisposeAsync();

        var replay = new MemoryTransport(transport.Written);
        await DiscordFrameCodec.ReadAsync(replay, default);
        var pong = await DiscordFrameCodec.ReadAsync(replay, default);
        pong.Opcode.Should().Be(DiscordOpcodes.Pong);
        pong.Payload.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task ClearActivity_OmitsTheActivityObject()
    {
        var ready = DiscordFrameCodec.Encode(
            DiscordOpcodes.Frame,
            Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"READY"}"""));
        var transport = new MemoryTransport(ready) { BlockOnEnd = true };
        var client = new DiscordIpcClient(() => transport);
        await client.ConnectAsync("123456789012345678", default);

        await client.SetActivityAsync(null, default);
        var written = transport.Written;
        await client.DisposeAsync();

        var replay = new MemoryTransport(written);
        await DiscordFrameCodec.ReadAsync(replay, default);
        var clear = await DiscordFrameCodec.ReadAsync(replay, default);
        Encoding.UTF8.GetString(clear.Payload).Should().NotContain("\"activity\"");
    }

    [Fact]
    public async Task HandshakeError_IsReportedAsUnavailable()
    {
        var error = DiscordFrameCodec.Encode(
            DiscordOpcodes.Frame,
            Encoding.UTF8.GetBytes(
                """{"cmd":"DISPATCH","evt":"ERROR","data":{"code":4000,"message":"Invalid Client ID"}}"""));
        var client = new DiscordIpcClient(() => new MemoryTransport(error));

        var act = async () => await client.ConnectAsync("123456789012345678", default);

        await act.Should().ThrowAsync<DiscordUnavailableException>()
            .WithMessage("*Invalid Client ID*");
    }
}
