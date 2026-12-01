using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Steam.Tests;

public sealed class SteamModuleTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-module-tests", Guid.NewGuid().ToString("n"));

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
    public void ConformancePassesAndDeclaresTheFourUseCases()
    {
        var services = new ModuleServices();
        services.Provide(Options(Path.Combine(_root, "absent-steam-root")));

        var report = ModuleConformance.Inspect(new SteamModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
        report.Commands
            .Select(type => type.GetCustomAttributes(typeof(CommandAttribute), false)
                .Cast<CommandAttribute>()
                .Single().Id)
            .Should().BeEquivalentTo(
            [
                "re.product/steam.list",
                "re.product/steam.status",
                "re.product/steam.install",
                "re.product/steam.play",
            ]);
        new SteamModule().Groups.Should().ContainSingle().Which.Rank.Should().Be(30);
    }

    [Fact]
    public async Task ListsInstalledSteamApps()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("--json", "steam", "list");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var payload = Payload(run.StandardOutput);
        payload.ValueKind.Should().Be(JsonValueKind.Array);
        var app = payload.EnumerateArray().Should().ContainSingle().Subject;
        app.GetProperty("appId").GetUInt32().Should().Be(105600u);
        app.GetProperty("name").GetString().Should().Be("Terraria");

        var text = await host.RunAsync("steam", "list");
        text.Succeeded.Should().BeTrue(text.StandardOutput + text.StandardError);
        text.StandardOutput.Should().Contain("Terraria").And.Contain("105600");
    }

    [Fact]
    public async Task StatusByNameReadsTheAppAndLaunchConfiguration()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteCompat(steamRoot, 105600, "proton_experimental", installed: true);
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("--json", "steam", "status", "Terraria");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var payload = Payload(run.StandardOutput);
        payload.GetProperty("appId").GetUInt32().Should().Be(105600u);
        payload.GetProperty("appName").GetString().Should().Be("Terraria");
        payload.GetProperty("installed").GetBoolean().Should().BeTrue();
        payload.GetProperty("installState").GetString().Should().Be("installed");
        payload.GetProperty("launch").GetProperty("compatTool").GetString()
            .Should().Be("proton_experimental");
        payload.GetProperty("next").GetString()
            .Should().Be("rl steam play 105600 --allow-launch");

        var text = await host.RunAsync("steam", "status", "Terraria");
        text.Succeeded.Should().BeTrue(text.StandardOutput + text.StandardError);
        text.StandardOutput.Should().Contain("Terraria").And.Contain("proton_experimental");
    }

    [Fact]
    public async Task RegistersEveryInstalledGameAsALauncherCard()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteInstalled(steamRoot, 1281930, "tModLoader", "tModLoader");
        WriteInstalled(steamRoot, 9, "Proton Experimental", "Proton - Experimental");
        await using var host = await StartAsync(steamRoot);

        host.Games.Select(game => game.Id).Should().BeEquivalentTo(
            ["steam:105600", "steam:1281930"]);
        var terraria = host.Games.Single(game => game.Id == "steam:105600");
        var state = await terraria.InspectGameAsync();

        state.DisplayName.Should().Be("Terraria");
        state.Ready.Should().BeTrue();
        state.InstallState.Should().Be(LauncherGameInstallState.Installed);
        state.InstallDetail.Should().Be("build 26751476");
        state.InstallEvidence!.Source.Should().Be("steam");
        state.Capabilities.ExternalStore.Should().Be("steam");
        state.Capabilities.ManagesInstall.Should().BeFalse();
        state.Capabilities.ManagesLaunch.Should().BeFalse();
        state.Next.Should().Be("rl steam play 105600 --allow-launch");
    }

    [Fact]
    public async Task LauncherCardRefusesAMappedCompatibilityToolThatIsMissing()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteCompat(steamRoot, 105600, "proton_experimental", installed: false);
        await using var host = await StartAsync(steamRoot);

        var state = await host.Games.Single().InspectGameAsync();

        state.Ready.Should().BeFalse();
        state.Summary.Should().Contain("proton_experimental").And.Contain("not installed");
        state.Next.Should().Be("rl steam status 105600");
    }

    [Fact]
    public async Task StatusExposesCachedArtworkWithoutFetching()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var cache = Path.Combine(steamRoot, "appcache", "librarycache", "105600");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "logo.png"), "not a real image");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("--json", "steam", "status", "Terraria");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var artwork = Payload(run.StandardOutput).GetProperty("artwork");
        artwork.GetProperty("kind").GetString().Should().Be("logo");
        artwork.GetProperty("path").GetString().Should()
            .EndWith(Path.Combine("105600", "logo.png"));
    }

    [Fact]
    public async Task UnknownNameIsARefusalWithTheStableCode()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("--json", "steam", "status", "Nope");

        run.Succeeded.Should().BeFalse();
        run.StandardOutput.Should().Contain("steam.app-not-found");
    }

    [Fact]
    public async Task PlayIsAPreviewUntilLaunchIsAllowed()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("steam", "play", "Terraria");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        run.StandardOutput.Should().Contain("preview")
            .And.Contain("rl steam play 105600 --allow-launch");
    }

    [Fact]
    public async Task PlayRefusesAMappedCompatibilityToolThatIsMissing()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteCompat(steamRoot, 105600, "proton_experimental", installed: false);
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("steam", "play", "Terraria", "--allow-launch");

        run.Succeeded.Should().BeFalse();
        run.StandardOutput.Should().Contain("steam.compat-tool-missing");
    }

    [Fact]
    public async Task InstallOfAnArbitraryAppIdIsAPreview()
    {
        var steamRoot = Path.Combine(_root, "steam");
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps"));
        File.WriteAllText(Path.Combine(steamRoot, "steam.sh"), "#!/bin/sh\n");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("steam", "install", "620");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        run.StandardOutput.Should().Contain("preview")
            .And.Contain("rl steam install 620 --allow-launch");
    }

    private async Task<ModuleTestHost> StartAsync(string steamRoot) =>
        await ModuleTestHost.StartAsync(
            new SteamModule(),
            new ModuleTestHostOptions
            {
                Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RL_STEAM_ROOT"] = steamRoot,
                },
                Settings = ["RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
            });

    private static ModuleOptions Options(string steamRoot) =>
        new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            })
            .WithSettings(["RL_STEAM_ROOT", "RELIB_STEAM_ROOT"]);

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload").Clone();
    }

    private static void WriteInstalled(
        string root,
        uint appId,
        string name,
        string installDirectory)
    {
        var steamApps = Path.Combine(root, "steamapps");
        var game = Path.Combine(steamApps, "common", installDirectory);
        Directory.CreateDirectory(game);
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

    private static void WriteCompat(
        string root,
        uint appId,
        string tool,
        bool installed)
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
}
