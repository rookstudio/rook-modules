using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Steam;

namespace Re.Module.Steam.Tests;

/// <summary>Steam's library is live on disk. One snapshot behind every surface means an app
/// installed while the launcher runs appears on cards and in commands together, without a module
/// reload and without two independent TTL clocks.</summary>
public sealed class SteamLiveCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-live-tests", Guid.NewGuid().ToString("n"));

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
    public async Task CommandSurfaceAndRegistrySeeAnAppInstalledAfterStart()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var clock = new TestTimeProvider();
        var services = new ModuleServices();
        services.Provide<TimeProvider>(clock);
        await using var host = await StartAsync(steamRoot, services);

        // The first read fixes the snapshot for both surfaces.
        (await host.ListGamesAsync()).Select(game => game.Id).Should().Equal("steam:105600");
        AppIds(await host.RunAsync("--json", "steam", "list")).Should().Equal(105600u);

        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2");

        // Before the TTL elapses the command reads the same snapshot the cards read.
        AppIds(await host.RunAsync("--json", "steam", "list")).Should().Equal(105600u);

        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));

        // The registry read refreshes the shared snapshot; the command at the same instant reuses
        // it instead of holding the registration-time library.
        (await host.ListGamesAsync()).Select(game => game.Id).Should()
            .BeEquivalentTo(new[] { "steam:105600", "steam:620" });
        AppIds(await host.RunAsync("--json", "steam", "list")).Should()
            .BeEquivalentTo(new[] { 105600u, 620u });

        // Name resolution and status come from that same refreshed snapshot.
        var status = await host.RunAsync("--json", "steam", "status", "Portal 2");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        using var document = JsonDocument.Parse(status.StandardOutput.Trim());
        document.RootElement.GetProperty("data").GetProperty("payload")
            .GetProperty("appId").GetUInt32().Should().Be(620u);
    }

    [Fact]
    public async Task TheProviderAndCommandsShareOneDiscoveryPerRefresh()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var clock = new TestTimeProvider();
        var discovers = 0;
        var source = new SteamCatalogSource(
            new SteamDiscoveryOptions(Root: steamRoot),
            options =>
            {
                discovers++;
                return SteamEnvironment.DiscoverAll(options);
            },
            clock);
        var operations = new SteamOperations(source.Catalog);
        var provider = new SteamGameStatusProvider(source);

        AppIds(await ListAsync(operations)).Should().Equal(105600u);
        discovers.Should().Be(1);

        // The registry reads the command's snapshot instead of re-discovering.
        (await provider.ListAsync()).Select(game => game.Id).Should().Equal("steam:105600");
        discovers.Should().Be(1);

        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2");
        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));

        // The registry refreshes once; the command then reads that same refreshed snapshot.
        (await provider.ListAsync()).Select(game => game.Id).Should()
            .BeEquivalentTo(new[] { "steam:105600", "steam:620" });
        discovers.Should().Be(2);
        AppIds(await ListAsync(operations)).Should().BeEquivalentTo(new[] { 105600u, 620u });
        discovers.Should().Be(2);
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastKnownLibrary()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var clock = new TestTimeProvider();
        var fail = false;
        var source = new SteamCatalogSource(
            new SteamDiscoveryOptions(Root: steamRoot),
            options => fail
                ? throw new IOException("Steam root became unreadable.")
                : SteamEnvironment.DiscoverAll(options),
            clock);
        var provider = new SteamGameStatusProvider(source);

        (await provider.ListAsync()).Select(game => game.Id).Should().Equal("steam:105600");

        fail = true;
        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));

        (await provider.ListAsync()).Select(game => game.Id).Should().Equal("steam:105600");
    }

    private static async Task<ProductCommandResult> ListAsync(SteamOperations operations) =>
        await operations.ExecuteAsync(
            "steam.list",
            new SteamListInput(),
            new NoContext(),
            CancellationToken.None);

    private static uint[] AppIds(ProductCommandResult result)
    {
        result.Succeeded.Should().BeTrue(string.Join("; ", result.Fields));
        return result.Payload.Should().BeOfType<SteamAppView[]>().Subject
            .Select(app => app.AppId)
            .ToArray();
    }

    private static uint[] AppIds(ModuleRun run)
    {
        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        using var document = JsonDocument.Parse(run.StandardOutput.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload")
            .EnumerateArray()
            .Select(app => app.GetProperty("appId").GetUInt32())
            .ToArray();
    }

    private Task<ModuleTestHost> StartAsync(string steamRoot, ModuleServices services) =>
        ModuleTestHost.StartAsync(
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
        string installDirectory)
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
                "StateFlags"		"4"
                "installdir"		"{{installDirectory}}"
                "buildid"		"26751476"
            }
            """);
    }

    private sealed class NoContext : IExecutionContext
    {
        public PluginId Caller => new("re.module.steam.tests");

        public Microsoft.Extensions.Logging.ILogger Log => null!;

        public IJobs Jobs => null!;

        public IPrompt Prompt => null!;

        public IServiceProvider Services => null!;
    }
}
