using FluentAssertions;
using Re.Module.Netplay.Desktop;
using Re.Product;
using Re.Vocab.Core;
using Rook.Desktop.Sdk;

namespace Re.Module.Netplay.Tests;

public sealed class DesktopInviteProfileIntegrationTests
{
    private const string RawParty = "RLPARTY1:AAAA";
    private const string RawProfile = "RLSHARE1:BBBB";
    private const string HostItemId = "netplay.host.abc";
    private const string StopItemId = "netplay.stop.def";

    [Fact]
    public void OptionalEcoPrefixMatchesButOtherNamespacesRemainSignificant()
    {
        PartyGameIds.Equal("minecraft", "eco:minecraft").Should().BeTrue();
        PartyGameIds.Equal("eco:minecraft", "MINECRAFT").Should().BeTrue();
        PartyGameIds.Equal("eco:eco:minecraft", "minecraft").Should().BeFalse();
        PartyGameIds.Equal("steam:minecraft", "minecraft").Should().BeFalse();
        PartyGameIds.Equal("eco:steam:minecraft", "steam:minecraft").Should().BeTrue();
        PartyGameIds.Equal("eco:steam:minecraft", "minecraft").Should().BeFalse();
        PartyGameIds.Equal("", "minecraft").Should().BeFalse();
    }

    [Fact]
    public void EnvelopeRoundTripsRawInviteAndProfileUnchanged()
    {
        var packed = PartyProfileEnvelope.Pack(RawParty, RawProfile, "minecraft");

        packed.Should().StartWith(PartyProfileEnvelope.Prefix);
        PartyProfileEnvelope.TrySplit(packed, out var party, out var envelope, out var error)
            .Should().BeTrue(error);
        party.Should().Be(RawParty);
        envelope.Should().NotBeNull();
        envelope!.ProfileCode.Should().Be(RawProfile);
        envelope.ProfileGameId.Should().Be("minecraft");

        PartyProfileEnvelope.TrySplit(RawParty, out var rawParty, out var rawEnvelope, out error)
            .Should().BeTrue(error);
        rawParty.Should().Be(RawParty);
        rawEnvelope.Should().BeNull();
    }

    [Theory]
    [InlineData("https://example.com/share.rlshare")]
    [InlineData("http://example.com/x")]
    [InlineData("file:///tmp/profile")]
    [InlineData("/etc/passwd")]
    [InlineData("../profile")]
    [InlineData(@"C:\profiles\x")]
    [InlineData("RLSHARE1:has space")]
    public void EnvelopeRefusesLinksAndPathsInProfile(string profile)
    {
        var act = () => PartyProfileEnvelope.Pack(RawParty, profile);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void EnvelopeRejectsMalformedAndOversizedInvites()
    {
        PartyProfileEnvelope.TrySplit("RLPARTY1:ok\nRLPARTY1:ok", out _, out _, out _).Should().BeFalse();
        PartyProfileEnvelope.TryUnpack("RLPARTYE1:!!!", out _, out _).Should().BeFalse();
        var oversizedParty = PartyProfileEnvelope.PartyPrefix + new string('a', PartyProfileEnvelope.MaxPartyChars + 1);
        PartyProfileEnvelope.TrySplit(oversizedParty, out _, out _, out _).Should().BeFalse();
        var act = () => PartyProfileEnvelope.Pack(oversizedParty, RawProfile);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("tcp", "25565", "null", "TCP 25565")]
    [InlineData("udp", "25565", "null", "UDP 25565")]
    [InlineData("tcp+udp", "25565", "19132", "TCP 25565 · UDP 19132")]
    public async Task PreviewPortsCarriesProtocolAndEveryPort(string protocol, string port, string udpPort, string expected)
    {
        var preview = $$"""{"sessionId":"s1","gameId":"minecraft","gameName":"Minecraft","port":{{port}},"udpPort":{{udpPort}},"protocol":"{{protocol}}","expiresAt":"2026-12-23T23:00:00Z"}""";
        var exchange = new FakeExchange(preview);
        var vm = new NetplayViewModel(BuildContext(exchange: exchange), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = RawParty;

        await vm.PreviewJoinCommand.ExecuteAsync();

        vm.PreviewPorts.Should().Be(expected);
    }

    [Fact]
    public async Task ChangeInvitationClearsPreviewWithoutConnectingAndIsDisabledWhileBusy()
    {
        var gate = new TaskCompletionSource<SurfaceExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = new FakeExchange(RawPreviewJson(), previewGate: gate);
        var vm = new NetplayViewModel(BuildContext(exchange: exchange), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = RawParty;
        var pending = vm.PreviewJoinCommand.ExecuteAsync();
        vm.IsBusy.Should().BeTrue();
        vm.ChangeInvitationCommand.CanExecute(null).Should().BeFalse();

        gate.SetResult(new SurfaceExchangeResult(RawPreviewJson(), Revision: "rev-1"));
        await pending;

        vm.HasJoinPreview.Should().BeTrue();
        vm.ChangeInvitationCommand.CanExecute(null).Should().BeTrue();
        vm.ChangeInvitationCommand.Execute(null);
        vm.JoinCodeInput.Should().BeEmpty();
        vm.HasJoinPreview.Should().BeFalse();
        vm.HasJoinPreviewError.Should().BeFalse();
        exchange.Requests.Should().NotContain(r => r.Action == "join");
        vm.ChangeInvitationCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task RawInvitePreviewsAndJoinsWithExactRevision()
    {
        var exchange = new FakeExchange(RawPreviewJson());
        var refreshed = 0;
        var vm = new NetplayViewModel(
            BuildContext(exchange: exchange, refresh: () => refreshed++),
            _ => Task.CompletedTask);
        await vm.InitializeAsync();

        vm.JoinCodeInput = RawParty;
        await vm.PreviewJoinCommand.ExecuteAsync();

        vm.HasJoinPreview.Should().BeTrue();
        vm.HasJoinPreviewError.Should().BeFalse();
        vm.PreviewGameName.Should().Be("Minecraft");
        vm.PreviewHost.Should().Be("Alex");
        vm.PreviewPorts.Should().Be("TCP 25565");
        vm.PreviewHasProfile.Should().BeFalse();
        vm.JoinActionLabel.Should().Be("Join");
        vm.CanJoin.Should().BeTrue();
        exchange.Requests.Single(r => r.Action == "previewInvite").Input.Should().Be(RawParty);
        exchange.Requests.Single(r => r.Action == "previewInvite").ItemId.Should().BeNull();

        await vm.JoinCommand.ExecuteAsync();

        var join = exchange.Requests.Single(r => r.Action == "join");
        join.Input.Should().Be(RawParty);
        join.ItemId.Should().BeNull();
        join.Revision.Should().Be("rev-1");
        join.Options!["launch"].Should().Be("false");
        refreshed.Should().Be(1);
        vm.HasNotice.Should().BeTrue();
        vm.JoinCodeInput.Should().BeEmpty();
    }

    [Fact]
    public async Task ProfileHintMismatchBlocksJoinButOptionalEcoPrefixMatches()
    {
        var mismatched = new FakeExchange(RawPreviewJson());
        var vm = new NetplayViewModel(BuildContext(exchange: mismatched, profiles: new FakeProfiles()), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = PartyProfileEnvelope.Pack(RawParty, RawProfile, "other-game");
        await vm.PreviewJoinCommand.ExecuteAsync();

        vm.PreviewHasProfile.Should().BeTrue();
        vm.PreviewProfileMismatch.Should().BeTrue();
        vm.CanJoin.Should().BeFalse();
        vm.PreviewProfileNotice.Should().Contain("other-game");
        await vm.JoinCommand.ExecuteAsync();
        mismatched.Requests.Should().NotContain(r => r.Action == "join");

        var matching = new FakeExchange(RawPreviewJson());
        var vm2 = new NetplayViewModel(BuildContext(exchange: matching, profiles: new FakeProfiles()), _ => Task.CompletedTask);
        await vm2.InitializeAsync();
        vm2.JoinCodeInput = PartyProfileEnvelope.Pack(RawParty, RawProfile, "eco:minecraft");
        await vm2.PreviewJoinCommand.ExecuteAsync();

        vm2.PreviewProfileMismatch.Should().BeFalse();
        vm2.CanJoin.Should().BeTrue();
    }

    [Fact]
    public async Task AttachedProfileIsNeverImportedOrJoinedWhenReceiveDeclines()
    {
        var exchange = new FakeExchange(RawPreviewJson());
        var profiles = new FakeProfiles { ReceiveResult = false };
        var vm = new NetplayViewModel(BuildContext(exchange: exchange, profiles: profiles), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = PartyProfileEnvelope.Pack(RawParty, RawProfile, "minecraft");
        await vm.PreviewJoinCommand.ExecuteAsync();

        profiles.Received.Should().BeEmpty();
        vm.PreviewProfileText.Should().Contain("review");

        await vm.JoinCommand.ExecuteAsync();

        profiles.Received.Should().ContainSingle();
        profiles.Received[0].Code.Should().Be(RawProfile);
        profiles.Received[0].GameId.Should().Be("minecraft");
        exchange.Requests.Should().NotContain(r => r.Action == "join");
        vm.HasNotice.Should().BeTrue();
        vm.Notice.Should().Contain("cancelled");

        profiles.ReceiveResult = true;
        await vm.JoinCommand.ExecuteAsync();

        profiles.Received.Should().HaveCount(2);
        exchange.Requests.Single(r => r.Action == "join").Input.Should().Be(RawParty);
    }

    [Fact]
    public async Task EnvelopeStillJoinsRawPartyWhenSharingIsUnavailable()
    {
        var exchange = new FakeExchange(RawPreviewJson());
        var vm = new NetplayViewModel(BuildContext(exchange: exchange, profiles: null), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = PartyProfileEnvelope.Pack(RawParty, RawProfile, "minecraft");
        await vm.PreviewJoinCommand.ExecuteAsync();

        vm.PreviewHasProfile.Should().BeTrue();
        vm.PreviewProfileNotice.Should().Contain("without the profile");
        vm.JoinActionLabel.Should().Be("Join without profile");

        await vm.JoinCommand.ExecuteAsync();

        exchange.Requests.Single(r => r.Action == "join").Input.Should().Be(RawParty);
        vm.Notice.Should().Contain("without the shared profile");
    }

    [Fact]
    public async Task RawInviteStillWorksWhenSharingIsUnavailable()
    {
        var exchange = new FakeExchange(RawPreviewJson());
        var vm = new NetplayViewModel(BuildContext(exchange: exchange, profiles: null), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = RawParty;
        await vm.PreviewJoinCommand.ExecuteAsync();

        vm.PreviewHasProfile.Should().BeFalse();
        vm.JoinActionLabel.Should().Be("Join");

        await vm.JoinCommand.ExecuteAsync();
        exchange.Requests.Single(r => r.Action == "join").Input.Should().Be(RawParty);
    }

    [Fact]
    public async Task SessionsShowActivePriorityAndConnectionAddressWithoutSecrets()
    {
        var sessions = """
            [
              {"sessionId":"s1","gameId":"minecraft","role":"host","state":"running","live":true,
               "players":2,"latencyMs":35,"port":25565,"udpPort":19132,"stopItemId":"netplay.stop.def"},
              {"sessionId":"s2","gameId":"minecraft","role":"join","state":"running","live":true,
               "address":"127.0.0.1:51234","port":51234},
              {"sessionId":"s3","gameId":"minecraft","role":"join","state":"not-running","live":false}
            ]
            """;
        var exchange = new FakeExchange(RawPreviewJson(), sessions);
        var requested = new List<string>();
        var vm = new NetplayViewModel(
            BuildContext(exchange: exchange, requestForm: requested.Add),
            _ => Task.CompletedTask);
        await vm.InitializeAsync();

        vm.Sessions.Should().HaveCount(3);
        vm.HasActiveSessions.Should().BeTrue();
        vm.ShowFrontDoors.Should().BeFalse();

        var host = vm.Sessions[0];
        host.IsHost.Should().BeTrue();
        host.IsLive.Should().BeTrue();
        host.State.Should().Be("Running");
        host.StatusText.Should().Be("port 25565, udp 19132");
        host.PlayersText.Should().Be("2 players");
        host.LatencyText.Should().Be("35 ms");
        host.CanCopyInvite.Should().BeTrue();
        host.CanStop.Should().BeTrue();

        var joined = vm.Sessions[1];
        joined.IsHost.Should().BeFalse();
        joined.State.Should().Be("Running");
        joined.StatusText.Should().Be("Connect to 127.0.0.1:51234");
        joined.StatusText.Should().NotContain("RLPARTY");

        var stale = vm.Sessions[2];
        stale.IsLive.Should().BeFalse();
        stale.State.Should().Be("Not running");
        stale.StatusText.Should().BeEmpty();
        stale.CanCopyInvite.Should().BeFalse();

        stale.StopCommand!.Execute(null);
        requested.Should().BeEmpty();
        host.StopCommand!.Execute(null);
        requested.Should().ContainSingle().Which.Should().Be(StopItemId);
    }

    [Fact]
    public async Task StaleRecordsDoNotHideFrontDoors()
    {
        var sessions = """
            [{"sessionId":"s3","gameId":"minecraft","role":"host","state":"not-running","live":false}]
            """;
        var vm = new NetplayViewModel(
            BuildContext(exchange: new FakeExchange(RawPreviewJson(), sessions)),
            _ => Task.CompletedTask);
        await vm.InitializeAsync();

        vm.Sessions.Should().NotBeEmpty();
        vm.HasActiveSessions.Should().BeFalse();
        vm.ShowFrontDoors.Should().BeTrue();
    }

    [Fact]
    public async Task SnapshotFallbackRowsUseHumanStateWithoutDuplicateStatus()
    {
        var vm = new NetplayViewModel(BuildContext(exchange: null), _ => Task.CompletedTask);
        await vm.InitializeAsync();

        var row = vm.Sessions.Single();
        row.State.Should().Be("Running");
        row.StatusText.Should().Be("port 25565");
        row.StatusText.Should().NotBe(row.State);
    }

    [Fact]
    public async Task CopyInviteUsesRawCodeOrExplicitlySelectedProfile()
    {
        var sessions = """
            [{"sessionId":"s1","gameId":"minecraft","role":"host","state":"running","live":true,
              "port":25565,"stopItemId":"netplay.stop.def"}]
            """;
        var exchange = new FakeExchange(RawPreviewJson(), sessions, inviteOutput: RawParty);
        var profiles = new FakeProfiles { ExportResult = RawProfile };
        profiles.ProfilesByGame["minecraft"] = [new DesktopProfileOption("p1", "Minecraft")];
        var copied = new List<string>();
        var vm = new NetplayViewModel(
            BuildContext(exchange: exchange, profiles: profiles),
            text => { copied.Add(text); return Task.CompletedTask; });
        await vm.InitializeAsync();
        var row = vm.Sessions.Single();

        row.Profiles.Select(p => p.Name).Should().Equal("No profile", "Minecraft");
        row.SelectedProfile.IsNone.Should().BeTrue();
        row.CopyInviteLabel.Should().Be("Copy invitation");

        await row.CopyInviteCommand!.ExecuteAsync();
        copied.Should().Equal(RawParty);
        profiles.Exported.Should().BeEmpty();
        exchange.Requests.Single(r => r.Action == "invite").Input.Should().Be("s1");
        exchange.Requests.Single(r => r.Action == "invite").ItemId.Should().BeNull();

        row.SelectedProfile = row.Profiles[1];
        row.CopyInviteLabel.Should().Be("Copy invitation with profile");
        await row.CopyInviteCommand!.ExecuteAsync();

        copied.Should().HaveCount(2);
        copied[1].Should().StartWith(PartyProfileEnvelope.Prefix);
        profiles.Exported.Should().Equal("p1");
        PartyProfileEnvelope.TrySplit(copied[1], out var party, out var envelope, out var error)
            .Should().BeTrue(error);
        party.Should().Be(RawParty);
        envelope!.ProfileCode.Should().Be(RawProfile);
        envelope.ProfileGameId.Should().Be("minecraft");
        row.HasCopied.Should().BeTrue();
    }

    [Fact]
    public async Task FailedProfileExportCopiesNothing()
    {
        var sessions = """
            [{"sessionId":"s1","gameId":"minecraft","role":"host","state":"running","live":true,
              "stopItemId":"netplay.stop.def"}]
            """;
        var exchange = new FakeExchange(RawPreviewJson(), sessions, inviteOutput: RawParty);
        var profiles = new FakeProfiles { ExportFailure = new InvalidOperationException("profile is busy") };
        profiles.ProfilesByGame["minecraft"] = [new DesktopProfileOption("p1", "Minecraft")];
        var copied = new List<string>();
        var vm = new NetplayViewModel(
            BuildContext(exchange: exchange, profiles: profiles),
            text => { copied.Add(text); return Task.CompletedTask; });
        await vm.InitializeAsync();
        var row = vm.Sessions.Single();
        row.SelectedProfile = row.Profiles[1];

        await row.CopyInviteCommand!.ExecuteAsync();

        copied.Should().BeEmpty();
        vm.HasError.Should().BeTrue();
        row.HasCopied.Should().BeFalse();
    }

    [Fact]
    public async Task HostOpensExistingFormReviewAndGameNamesComeFromSnapshotOrExchange()
    {
        var exchange = new FakeExchange(
            RawPreviewJson(),
            games: """[{"gameId":"eco:minecraft","displayName":"Minecraft","hostItemId":"netplay.host.abc"}]""");
        var requested = new List<string>();
        var vm = new NetplayViewModel(
            BuildContext(exchange: exchange, requestForm: requested.Add),
            _ => Task.CompletedTask);
        await vm.InitializeAsync();

        vm.HostGames.Should().ContainSingle();
        vm.HostGames[0].Title.Should().Be("Minecraft");
        vm.SelectedHostGame.Should().Be(vm.HostGames[0]);
        vm.HostCommand.Execute(null);

        requested.Should().Equal(HostItemId);
        exchange.Requests.Should().NotContain(r => r.Action == "host");
    }

    [Fact]
    public async Task PreviewErrorIsShownAndJoinIsUnavailable()
    {
        var exchange = new FakeExchange(
            RawPreviewJson(),
            previewFailure: new InvalidOperationException("The invite has expired."));
        var vm = new NetplayViewModel(BuildContext(exchange: exchange), _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.JoinCodeInput = RawParty;

        await vm.PreviewJoinCommand.ExecuteAsync();

        vm.HasJoinPreview.Should().BeFalse();
        vm.HasJoinPreviewError.Should().BeTrue();
        vm.JoinPreviewError.Should().Be("The invite has expired.");
        vm.CanJoin.Should().BeFalse();
    }

    [Fact]
    public async Task OversizedExportedProfileRefusesToCopyAndSuggestsAFile()
    {
        var sessions = """
            [{"sessionId":"s1","gameId":"minecraft","role":"host","state":"running","live":true,
              "stopItemId":"netplay.stop.def"}]
            """;
        var exchange = new FakeExchange(RawPreviewJson(), sessions, inviteOutput: RawParty);
        var profiles = new FakeProfiles
        {
            ExportResult = "RLSHARE1:" + new string('a', PartyProfileEnvelope.MaxProfileChars),
        };
        profiles.ProfilesByGame["minecraft"] = [new DesktopProfileOption("p1", "Minecraft")];
        var copied = new List<string>();
        var vm = new NetplayViewModel(
            BuildContext(exchange: exchange, profiles: profiles),
            text => { copied.Add(text); return Task.CompletedTask; });
        await vm.InitializeAsync();
        var row = vm.Sessions.Single();
        row.SelectedProfile = row.Profiles[1];

        await row.CopyInviteCommand!.ExecuteAsync();

        copied.Should().BeEmpty();
        vm.HasError.Should().BeTrue();
        vm.Error.Should().Contain("Share it as a file");
        row.HasCopied.Should().BeFalse();
    }

    private static string RawPreviewJson() =>
        """{"sessionId":"s1","gameId":"minecraft","gameName":"Minecraft","hostName":"Alex","port":25565,"udpPort":null,"protocol":"tcp","expiresAt":"2026-12-23T23:00:00Z"}""";

    private static DesktopSurfaceContext BuildContext(
        FakeExchange? exchange = null,
        FakeProfiles? profiles = null,
        Action<string>? requestForm = null,
        Action? refresh = null)
    {
        var surface = new ModuleSurface(
            "netplay.status",
            "Netplay",
            [
                new SurfaceSection("netplay.overview", "Netplay",
                    [new SurfaceItem("netplay.overview.empty", "No netplay sessions", "Host a game to start.")]),
                new SurfaceSection("netplay.games", "Games",
                [
                    new SurfaceItem(HostItemId, "Host this game", "Start a background tunnel.", "minecraft")
                    {
                        Form = new SurfaceForm(
                            Array.Empty<SettingField>(),
                            Submit: "Host party",
                            Revision: "host-rev",
                            Effects: ["network", "process", "write"]),
                    },
                    new SurfaceItem(StopItemId, "Host session abcdef12", "minecraft · running · port 25565", "minecraft")
                    {
                        Form = new SurfaceForm(
                            Array.Empty<SettingField>(),
                            Submit: "Stop session",
                            Revision: "stop-rev",
                            Effects: ["delete", "process"]),
                    },
                ]),
            ]);
        return new DesktopSurfaceContext(surface, _ => { }, refresh ?? (() => { }), () => { }, false)
        {
            RequestForm = requestForm,
            ExchangeAsync = exchange is null ? null : exchange.HandleAsync,
            Profiles = profiles,
        };
    }

    private sealed class FakeExchange(
        string previewOutput,
        string sessions = "[]",
        string games = "[]",
        string inviteOutput = RawParty,
        Exception? previewFailure = null,
        TaskCompletionSource<SurfaceExchangeResult>? previewGate = null)
    {
        public List<SurfaceExchangeRequest> Requests { get; } = [];

        public Task<SurfaceExchangeResult> HandleAsync(SurfaceExchangeRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return request.Action switch
            {
                "sessions" => Task.FromResult(new SurfaceExchangeResult(sessions)),
                "games" => Task.FromResult(new SurfaceExchangeResult(games)),
                "previewInvite" => previewFailure is not null
                    ? Task.FromException<SurfaceExchangeResult>(previewFailure)
                    : previewGate is not null
                        ? previewGate.Task
                        : Task.FromResult(new SurfaceExchangeResult(previewOutput, Revision: "rev-1")),
                "join" => Task.FromResult(new SurfaceExchangeResult(
                    """{"sessionId":"s1","gameId":"minecraft","role":"join","address":"127.0.0.1:51234","port":51234,"status":"running"}""")),
                "invite" => Task.FromResult(new SurfaceExchangeResult(inviteOutput)),
                _ => Task.FromException<SurfaceExchangeResult>(
                    new InvalidOperationException($"Unexpected exchange action {request.Action}.")),
            };
        }
    }

    private sealed class FakeProfiles : IDesktopProfileExchange
    {
        public Dictionary<string, IReadOnlyList<DesktopProfileOption>> ProfilesByGame { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public List<(string Code, string GameId)> Received { get; } = [];
        public List<string> Exported { get; } = [];
        public bool ReceiveResult { get; set; } = true;
        public string ExportResult { get; set; } = RawProfile;
        public Exception? ExportFailure { get; set; }

        public IReadOnlyList<DesktopProfileOption> Profiles(string gameId) =>
            ProfilesByGame.TryGetValue(gameId, out var options) ? options : [];

        public Task<bool> ReceiveAsync(string code, string gameId, CancellationToken ct)
        {
            Received.Add((code, gameId));
            return Task.FromResult(ReceiveResult);
        }

        public Task<string> ExportAsync(string profileId, CancellationToken ct)
        {
            Exported.Add(profileId);
            return ExportFailure is null
                ? Task.FromResult(ExportResult)
                : Task.FromException<string>(ExportFailure);
        }
    }
}
