using FluentAssertions;
using Re.Abi;
using Re.Kernel.Contracts;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Steam.Tests;

/// <summary>Direct Steam store cards hand their launch to the Steam client through the shared
/// launch boundary. The tests use the discovered local Steam files and a recording starter, so no
/// real Steam client or game process is ever started.</summary>
public sealed class SteamDirectLaunchTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-launch-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task CardPublishesExplicitGlobalInstallTargetWithTypedLaunchSubject()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        var card = (await host.ListGamesAsync()).Should().ContainSingle().Subject;
        var status = await card.InspectAsync();

        var target = status.Targets.Should().ContainSingle().Subject;
        target.GameId.Should().Be(status.Id);
        target.GameName.Should().Be(status.DisplayName);
        target.Id.Should().Be("install");
        target.Name.Should().Be(status.DisplayName);
        target.Kind.Should().Be(GameTargetKind.Global);
        target.Isolation.Should().Be(GameTargetIsolation.GlobalMutation);
        target.Active.Should().BeTrue();
        target.Installed.Should().BeTrue();
        target.Facts["launch.kind"].Should().Be(SteamDirectLaunch.Kind);
        target.Facts["launch.subject"].Should().Be("105600");
        target.Capabilities.Should().Contain(GameTargetCapabilities.Launch);
        target.Rules.CanSelect.Should().BeFalse();
        target.Rules.CanCreate.Should().BeFalse();
        target.Rules.CanDelete.Should().BeFalse();

        status.Capabilities.CanLaunch.Should().BeTrue();
        status.Capabilities.SupervisesProcess.Should().BeFalse();
        status.OwningStore.Should().Be("steam");
        status.InstallEvidence!.Source.Should().Be("steam");
        status.Source.Should().Be(GameCardSources.Store);
        status.Kind.Should().Be("store");
    }

    [Fact]
    public async Task SteamProductPluginExportsLaunchableStorageAndSubjectKind()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        var services = host.Host.Services(SteamProductPlugin.Id);
        services.GetService(typeof(ILaunchable)).Should().BeOfType<SteamDirectLaunch>();
        services.GetService(typeof(IStorageBoundaryProvider)).Should().BeOfType<SteamLaunchStorage>();

        var kinds = host.Host
            .ExtensionPoint<SubjectKindDeclaration>(VocabularyPoints.SubjectKinds)
            .Contributions;
        var declaration = kinds.Should().ContainSingle(item =>
            item.Source == SteamProductPlugin.Id
            && item.Value.Kind == SteamDirectLaunch.Kind).Which.Value;
        declaration.Aspects.Should().Contain(Aspects.Launchable);
    }

    [Fact]
    public async Task DescribesTheSteamClientLaunchHandoffWithoutStartingAnything()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);

        var description = await launch.DescribeAsync(
            Subject("105600"), new LaunchRequest(), CancellationToken.None);

        Path.GetFileNameWithoutExtension(description.Executable).Should().BeOneOf("steam", "steam_osx");
        description.Arguments.Should().Equal("steam://run/105600");
        description.WorkingArea.Should().Be(Path.GetFullPath(steamRoot));
        description.Areas.Should().BeEmpty();
        description.Environment.Should().BeEmpty();
        description.Secrets.Should().BeEmpty();
        description.Ownership.Should().Be(ProcessOwnership.Handoff);
        description.Caveat.Should().NotBeNullOrWhiteSpace();
        description.Play.Should().NotBeNull();
        description.Play!.GameId.Should().Be("steam:105600");
        description.Play.Tracking.Should().Be(PlayTracking.External);
    }

    [Fact]
    public async Task ApprovedLaunchHandsOffTheExactRequestToTheProcessStarter()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);
        var request = new LaunchRequest();
        var description = await launch.DescribeAsync(
            Subject("105600"), request, CancellationToken.None);
        var starter = new RecordingStarter();

        var outcome = await launch.StartAsync(
            Subject("105600"), request, description, starter, CancellationToken.None);

        outcome.Started.Should().BeTrue();
        outcome.Successful.Should().BeTrue();
        var spec = starter.Specs.Should().ContainSingle().Subject;
        spec.Executable.Should().Be(description.Executable);
        spec.Arguments.Should().Equal(description.Arguments);
        spec.WorkingArea.Should().Be(description.WorkingArea);
        spec.Areas.Should().BeEmpty();
        spec.Environment.Should().BeEmpty();
        spec.Secrets.Should().BeEmpty();
        spec.Censor.Should().BeEmpty();
        spec.WaitForExit.Should().BeFalse();
        spec.Ownership.Should().Be(ProcessOwnership.Handoff);
        spec.ScrubSensitiveEnvironment.Should().BeTrue();
    }

    [Fact]
    public async Task ApprovedLaunchRefusesWhenTheAppIsNoLongerReady()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var clock = new TestTimeProvider();
        var services = new ModuleServices();
        services.Provide<TimeProvider>(clock);
        await using var host = await StartAsync(steamRoot, services);
        var launch = PluginService<ILaunchable>(host);
        var request = new LaunchRequest();
        var description = await launch.DescribeAsync(
            Subject("105600"), request, CancellationToken.None);

        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria", stateFlags: 256);
        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));
        var starter = new RecordingStarter();

        var outcome = await launch.StartAsync(
            Subject("105600"), request, description, starter, CancellationToken.None);

        outcome.Started.Should().BeFalse();
        outcome.Successful.Should().BeFalse();
        outcome.Error.Should().Contain("installing");
        starter.Specs.Should().BeEmpty();
    }

    [Fact]
    public async Task NotReadyAppIsBlockedBeforeAnyDescriptionOrStarter()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria", stateFlags: 256);
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);

        var describe = () => launch.DescribeAsync(
            Subject("105600"), new LaunchRequest(), CancellationToken.None);

        await describe.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*installing*rl steam status 105600*");
    }

    [Fact]
    public async Task MissingCompatibilityToolAndUninstalledAppAreBlocked()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteCompat(steamRoot, 105600, "GE-Proton", installed: false);
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);

        var describe = () => launch.DescribeAsync(
            Subject("105600"), new LaunchRequest(), CancellationToken.None);
        await describe.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*GE-Proton*not installed*");

        var unknown = () => launch.DescribeAsync(
            Subject("620"), new LaunchRequest(), CancellationToken.None);
        await unknown.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not an installed Steam game*");
    }

    [Fact]
    public async Task LaunchRefusesExecutableArgumentsAndUnsupportedRequestSelections()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);

        LaunchRequest[] unsupported =
        [
            new LaunchRequest(ExecutableTarget: "/bin/echo"),
            new LaunchRequest(Arguments: ["--windowed"]),
            new LaunchRequest(Offline: true),
            new LaunchRequest(ServerAddress: "127.0.0.1"),
            new LaunchRequest(ServerPort: 27015),
            new LaunchRequest(Identity: LaunchIdentity.Named("account")),
            new LaunchRequest(Identity: LaunchIdentity.Anonymous),
        ];
        foreach (var request in unsupported)
        {
            var describe = () => launch.DescribeAsync(
                Subject("105600"), request, CancellationToken.None);
            await describe.Should().ThrowAsync<InvalidOperationException>();
        }

        var wrongKind = () => launch.DescribeAsync(
            new EntityRef("steam:105600", "105600"),
            new LaunchRequest(),
            CancellationToken.None);
        await wrongKind.Should().ThrowAsync<ArgumentException>();

        var notExact = () => launch.DescribeAsync(
            Subject("0105600"), new LaunchRequest(), CancellationToken.None);
        await notExact.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*exact Steam app id*");
    }

    [Fact]
    public async Task ApprovedDescriptionFromAnotherClientStateIsRefused()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);
        var request = new LaunchRequest();
        var description = await launch.DescribeAsync(
            Subject("105600"), request, CancellationToken.None);
        var starter = new RecordingStarter();

        var outcome = await launch.StartAsync(
            Subject("105600"),
            request,
            description with { Arguments = ["steam://run/620"] },
            starter,
            CancellationToken.None);

        outcome.Started.Should().BeFalse();
        outcome.Error.Should().Contain("does not match");
        starter.Specs.Should().BeEmpty();
    }

    [Fact]
    public async Task StorageDeclaresOnlyTheBorrowedWorkingAreaForProcessReadAccess()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);
        var launch = PluginService<ILaunchable>(host);
        var storage = PluginService<IStorageBoundaryProvider>(host);

        var description = await launch.DescribeAsync(
            Subject("105600"), new LaunchRequest(), CancellationToken.None);
        var declaration = await storage.DescribeAsync(
            Subject("105600"), CancellationToken.None);

        declaration.SealedSubtrees.Should().BeEmpty();
        var root = declaration.WritableRoots.Should().ContainSingle().Subject;
        root.Kind.Should().Be("fs");
        root.Target.Should().Be(description.WorkingArea);
        root.Target.Should().Be(Path.GetFullPath(steamRoot));
        root.Custody.Should().Be(Custody.Borrowed);
        root.Custody.Should().NotBe(Custody.Owned);
    }

    [Fact]
    public async Task StorageIsEmptyWhenSteamIsAbsent()
    {
        var steamRoot = Path.Combine(_root, "absent-steam");
        await using var host = await StartAsync(steamRoot);
        var storage = PluginService<IStorageBoundaryProvider>(host);

        var declaration = await storage.DescribeAsync(
            Subject("105600"), CancellationToken.None);

        declaration.WritableRoots.Should().BeEmpty();
        declaration.SealedSubtrees.Should().BeEmpty();
    }

    private static T PluginService<T>(ModuleTestHost host) where T : class =>
        (T)host.Host.Services(SteamProductPlugin.Id).GetService(typeof(T))!;

    private static EntityRef Subject(string appId) => new(SteamDirectLaunch.Kind, appId);

    private async Task<ModuleTestHost> StartAsync(
        string steamRoot,
        ModuleServices? services = null) =>
        await ModuleTestHost.StartAsync(
            new SteamModule(),
            new ModuleTestHostOptions
            {
                Services = services,
                Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RL_STEAM_ROOT"] = steamRoot,
                    ["RL_STEAM_HOME"] = _root,
                },
                Settings = ["RL_STEAM_ROOT", "RELIB_STEAM_ROOT", "RL_STEAM_HOME"],
            });

    private static void WriteInstalled(
        string root,
        uint appId,
        string name,
        string installDirectory,
        int stateFlags = 4)
    {
        var steamApps = Path.Combine(root, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamApps, "common", installDirectory));
        File.WriteAllText(Path.Combine(root, "steam.sh"), "#!/bin/sh\n");
        File.WriteAllText(
            Path.Combine(steamApps, $"appmanifest_{appId}.acf"),
            $$"""
            "AppState"
            {
                "appid"		"{{appId}}"
                "name"		"{{name}}"
                "StateFlags"		"{{stateFlags}}"
                "installdir"		"{{installDirectory}}"
                "buildid"		"26751476"
            }
            """);
    }

    private static void WriteCompat(string root, uint appId, string tool, bool installed)
    {
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "config.vdf"),
            $$"""
            "InstallConfigStore"
            {
                "Software"
                {
                    "Valve"
                    {
                        "Steam"
                        {
                            "CompatToolMapping"
                            {
                                "{{appId}}"
                                {
                                    "name" "{{tool}}"
                                    "priority" "250"
                                }
                            }
                        }
                    }
                }
            }
            """);
        if (installed)
        {
            Directory.CreateDirectory(Path.Combine(
                root, "steamapps", "common", "Proton - Experimental"));
        }
    }

    private sealed class RecordingStarter : IProcessStarter
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Task<ProcessOutcome> StartAsync(ProcessSpec spec, CancellationToken ct)
        {
            Specs.Add(spec);
            return Task.FromResult(new ProcessOutcome(
                Started: true,
                Successful: true,
                ExitCode: null,
                StandardOutput: null,
                StandardError: null,
                Error: null,
                TimeSpan.Zero));
        }
    }
}
