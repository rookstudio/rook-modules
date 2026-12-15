using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamClientTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                TestDirectory.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task BuildsExactLaunchDeepLinkAndWorkshopArguments()
    {
        var root = Path.Combine(_root, "steam");
        Directory.CreateDirectory(Path.Combine(root, "steamapps"));
        var environment = SteamEnvironment.Discover([], new SteamDiscoveryOptions(
            Root: root, Home: _root))!;
        var runner = new RecordingRunner();
        var client = new SteamClient(environment, runner);

        await client.LaunchAsync(1281930, ["-world", "My World"], default);
        await client.LaunchAsync(105600, null, default);
        await client.InstallAsync(105600, default);
        await client.ValidateAsync(105600, default);
        await client.DownloadWorkshopAsync(1281930, [2562953970, 2563309347], default);

        runner.Requests.Should().HaveCount(5);
        runner.Requests[0].Arguments.Should().ContainInOrder(
            "-applaunch", "1281930", "-world", "My World");
        runner.Requests[0].WaitForExit.Should().BeFalse();

        // Valve documents steam://run/<appid> for restarting through Steam. Explicit arguments
        // stay on the client front end because the URL command-line form is unreliable.
        runner.Requests[1].Arguments.Should().Contain("steam://run/105600");
        runner.Requests[1].WaitForExit.Should().BeFalse();

        // Install is a Valve-documented browser-protocol deep link; verify is its browser-protocol
        // sibling. Both are explicit user handoffs, not process or UI automation.
        runner.Requests[2].Arguments.Should().Contain("steam://install/105600");
        runner.Requests[3].Arguments.Should().Contain("steam://validate/105600");
        runner.Requests[2].WaitForExit.Should().BeFalse();
        runner.Requests[3].WaitForExit.Should().BeFalse();

        runner.Requests[4].Arguments.Should().ContainInOrder(
            "+workshop_download_item", "1281930", "2562953970",
            "+workshop_download_item", "1281930", "2563309347");
    }

    private sealed class RecordingRunner : ISteamCommandRunner
    {
        public List<SteamCommandSpec> Requests { get; } = [];

        public Task<SteamCommandResult> RunAsync(SteamCommandSpec spec, CancellationToken ct)
        {
            Requests.Add(spec);
            return Task.FromResult(new SteamCommandResult(true, 0, string.Empty, string.Empty));
        }
    }
}
