using FluentAssertions;
using Re.Product;
using Re.Steam;

namespace Re.Module.Steam.Tests;

public sealed class SteamStoreIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-store-tests", Guid.NewGuid().ToString("n"));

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
    public async Task DiscoversAndDescribesAFullSteamAppThroughTheGenericContract()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var screenshots = Path.Combine(
            steamRoot, "userdata", "123", "760", "remote", "105600", "screenshots");
        Directory.CreateDirectory(screenshots);
        var runner = new RecordingRunner();
        var integration = new SteamStoreIntegration(steamRoot, home: _root, runner: runner);

        integration.Kind.Should().Be("steam");
        integration.DisplayName.Should().Be("Steam");
        integration.InstallEvidenceKind.Should().Be("steam-appmanifest");
        integration.IsAvailable.Should().BeTrue();
        integration.Root.Should().Be(Path.GetFullPath(steamRoot));
        integration.LibraryContentRoots.Should().Equal(Path.Combine(steamRoot, "steamapps"));

        var apps = integration.Discover(["105600", "999"]);
        var app = apps.Should().ContainSingle().Subject;
        app.Kind.Should().Be("steam");
        app.Id.Should().Be("105600");
        app.Name.Should().Be("Terraria");
        app.Installed.Should().BeTrue();
        app.InstallState.Should().Be(SteamInstallState.Installed);
        app.LibraryRoot.Should().Be(Path.GetFullPath(steamRoot));
        app.BuildId.Should().Be("26751476");
        integration.FindApp("105600").Should().NotBeNull();
        integration.FindApp("999").Should().BeNull();

        var environment = integration.LaunchEnvironment(app);
        environment.Should().Contain("SteamAppId", "105600");
        environment.Should().Contain("SteamGameId", "105600");
        integration.CompatibilityPrefix(app).Should().Be(
            Path.Combine(Path.GetFullPath(steamRoot), "steamapps", "compatdata", "105600", "pfx"));
        integration.ExternalIdentity("105600").Should().Be(
            new GameExternalIdentity(SteamIdentity.AppKind, "105600"));
        integration.DescribeInstall(app).Should().Be("Steam appmanifest 105600");

        var roots = integration.CaptureRoots("105600", ContentInstanceIds.Single);
        roots.Should().ContainSingle();
        roots[0].Id.Should().Be("screenshots");
        roots[0].InstanceId.Should().Be(ContentInstanceIds.Single);
        roots[0].Path.Should().Be(screenshots);
        roots[0].MediaKind.Should().Be(CaptureMediaKinds.Image);
        roots[0].DisplayName.Should().Be("Steam screenshots");
        integration.CaptureRoots("999", ContentInstanceIds.Single).Should().BeEmpty();

        var rund = integration.BuildLaunchCommand(new StoreLaunchRequest("105600"));
        rund.Arguments.Should().Equal("steam://run/105600");
        var applaunch = integration.BuildLaunchCommand(
            new StoreLaunchRequest("105600", ["--windowed"]));
        applaunch.Arguments.Should().Equal("-applaunch", "105600", "--windowed");

        runner.Result = new SteamCommandResult(true, null, string.Empty, string.Empty);
        var launched = await integration.LaunchAsync(
            new StoreLaunchRequest("105600", ["--windowed"]));
        launched.Started.Should().BeTrue();
        runner.Specs.Should().ContainSingle();
        runner.Specs[0].Arguments.Should().Equal("-applaunch", "105600", "--windowed");
    }

    [Fact]
    public async Task MissingRootIsUnavailableAndRefusesLaunch()
    {
        var integration = new SteamStoreIntegration(
            Path.Combine(_root, "absent-steam"),
            home: _root);

        integration.IsAvailable.Should().BeFalse();
        integration.Root.Should().BeNull();
        integration.Discover(["105600"]).Should().BeEmpty();
        integration.FindApp("105600").Should().BeNull();
        integration.CaptureRoots("105600").Should().BeEmpty();
        var result = await integration.LaunchAsync(new StoreLaunchRequest("105600"));
        result.Started.Should().BeFalse();
        result.ErrorCode.Should().NotBeNullOrWhiteSpace();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    private static void WriteInstalled(
        string root,
        uint appId,
        string name,
        string installDirectory)
    {
        var steamApps = Path.Combine(root, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamApps, "common", installDirectory));
        File.WriteAllText(Path.Combine(root, "steam.sh"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(root, "steam.exe"), string.Empty);
        File.WriteAllText(
            Path.Combine(steamApps, $"appmanifest_{appId}.acf"),
            $$"""
            "AppState"
            {
                "appid"		"{{appId}}"
                "name"		"{{name}}"
                "StateFlags"		"4"
                "installdir"		"{{installDirectory}}"
                "buildid"		"26751476"
                "LastUpdated"		"1795704300"
            }
            """);
    }

    private sealed class RecordingRunner : ISteamCommandRunner
    {
        public SteamCommandResult Result { get; set; } =
            new(true, null, string.Empty, string.Empty);

        public List<SteamCommandSpec> Specs { get; } = [];

        public Task<SteamCommandResult> RunAsync(SteamCommandSpec spec, CancellationToken ct)
        {
            Specs.Add(spec);
            return Task.FromResult(Result);
        }
    }
}
