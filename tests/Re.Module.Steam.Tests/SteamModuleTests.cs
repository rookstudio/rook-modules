using System.Globalization;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Steam;
using Re.Vocab.Core;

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
    public void ConformancePassesAndDeclaresTheSevenUseCases()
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
                "re.product/steam.workshop",
                "re.product/steam.workshop.download",
                "re.product/steam.install",
                "re.product/steam.play",
                "re.product/steam.doctor",
            ]);
        new SteamModule().Groups.Should().ContainSingle().Which.Rank.Should().Be(30);
        report.StoreIntegrations.Should().Equal("steam");
    }

    [Fact]
    public async Task RegistersTheSteamStoreIntegrationForGenericConsumers()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        host.StoreIntegrations.Find("steam").Should().NotBeNull();
        var integration = host.Services.Find<StoreIntegrationRegistry>()!.Find("steam");
        integration.Should().NotBeNull();
        var app = integration!.FindApp("105600");
        app.Should().NotBeNull();
        app!.Name.Should().Be("Terraria");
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
        WriteInstalled(steamRoot, 250820, "SteamVR", "SteamVR");
        WriteInstalled(
            steamRoot, 228980, "Steamworks Common Redistributables", "Steamworks Shared");
        await using var host = await StartAsync(steamRoot);

        (await host.ListGamesAsync()).Select(game => game.Id).Should().BeEquivalentTo(
            ["steam:105600", "steam:1281930"]);
        var terraria = (await host.ListGamesAsync()).Single(game => game.Id == "steam:105600");
        var state = await terraria.InspectAsync();

        state.DisplayName.Should().Be("Terraria");
        state.Ready.Should().BeTrue();
        state.InstallState.Should().Be(LauncherGameInstallState.Installed);
        state.InstallDetail.Should().Be("build 26751476");
        state.InstallEvidence!.Source.Should().Be("steam");
        state.Capabilities.CanLaunch.Should().BeTrue();
        state.Capabilities.SupervisesProcess.Should().BeFalse();
        state.Capabilities.ManagesInstall.Should().BeFalse();
        state.Capabilities.ExternalStores.Should().Equal("steam");
        ((IExternalStoreGame)terraria).ExternalStores.Should().Equal("steam");
        state.OwningStore.Should().Be("steam");
        state.Source.Should().Be(GameCardSources.Store);
        state.Kind.Should().Be("store");
        state.ExternalIdentity.Should().Be(
            new GameExternalIdentity(SteamIdentity.AppKind, "105600"));
        state.Next.Should().Be("rl steam play 105600 --allow-launch");
    }

    [Fact]
    public async Task LauncherCardsFollowTheSteamLibraryWithoutAReload()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteInstalled(steamRoot, 9, "Proton Experimental", "Proton - Experimental");
        var clock = new TestTimeProvider();
        var services = new ModuleServices();
        services.Provide<TimeProvider>(clock);

        await using var host = await StartAsync(steamRoot, services);

        // Tools are runtimes, not games: only the installed title is a card.
        (await host.ListGamesAsync()).Select(game => game.Id).Should().Equal("steam:105600");
        var before = await (await host.ListGamesAsync()).Single().InspectAsync();
        before.Image.Should().BeNull();
        before.Branding.Should().BeNull();

        // Artwork that appears after an empty first read becomes visible on the next refresh.
        var logo = Path.Combine(
            steamRoot, "appcache", "librarycache", "105600", "logo.png");
        SteamArtImages.WritePng(logo, 640, 360, SteamArtImages.Pattern.Wordmark);
        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));
        var after = await (await host.ListGamesAsync()).Single(g => g.Id == "steam:105600")
            .InspectAsync();
        after.Branding!.Logo!.Source.Should().Be(logo);

        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2");
        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));

        (await host.ListGamesAsync()).Select(game => game.Id).Should()
            .BeEquivalentTo("steam:105600", "steam:620");

        File.Delete(Path.Combine(steamRoot, "steamapps", "appmanifest_105600.acf"));
        Directory.Delete(Path.Combine(steamRoot, "steamapps", "common", "Terraria"),
            recursive: true);
        clock.Advance(SteamGameStatusProvider.RefreshInterval + TimeSpan.FromSeconds(1));

        (await host.ListGamesAsync()).Select(game => game.Id).Should().Equal("steam:620");
    }

    [Fact]
    public async Task UninstalledManifestsAreHiddenUnlessAllIsRequested()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2", stateFlags: 1,
            createDirectory: false);
        await using var host = await StartAsync(steamRoot);

        (await host.ListGamesAsync()).Select(game => game.Id).Should().Equal("steam:105600");
        (await host.RunAsync("steam", "list")).StandardOutput.Should()
            .Contain("Terraria").And.NotContain("Portal 2");
        (await host.RunAsync("--json", "steam", "list", "--all")).StandardOutput.Should()
            .Contain("Portal 2");
    }

    [Fact]
    public async Task AnUpdatePendingGameIsReadyOnItsCardButAnInstallingGameIsNotPlayable()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria", stateFlags: 6);
        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2", stateFlags: 256,
            createDirectory: false);
        await using var host = await StartAsync(steamRoot);

        var terraria = (await host.ListGamesAsync()).Single(game => game.Id == "steam:105600");
        var card = await terraria.InspectAsync();
        card.Ready.Should().BeTrue();
        card.InstallState.Should().Be(LauncherGameInstallState.UpdatePending);
        card.Next.Should().Be("rl steam play 105600 --allow-launch");

        var install = await host.RunAsync("--json", "steam", "install", "620");
        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);
        var installPayload = Payload(install.StandardOutput);
        installPayload.GetProperty("alreadyInstalled").GetBoolean().Should().BeTrue();
        installPayload.GetProperty("installState").GetString().Should().Be("installing");
        installPayload.GetProperty("nextCommand").GetString().Should().Be("rl steam status 620");

        var play = await host.RunAsync("steam", "play", "620", "--allow-launch");
        play.Succeeded.Should().BeFalse();
        play.StandardOutput.Should().Contain("steam.not-ready");
    }

    [Fact]
    public async Task WorkshopVerifyFindsCompleteAndMissingRecordedItems()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var workshop = Path.Combine(steamRoot, "steamapps", "workshop");
        Directory.CreateDirectory(workshop);
        File.WriteAllText(
            Path.Combine(workshop, "appworkshop_105600.acf"),
            """
            "AppWorkshop"
            {
                "appid" "105600"
                "WorkshopItemsInstalled"
                {
                    "1" { "size" "6" "timeupdated" "1700000000" "manifest" "1" }
                    "2" { "size" "7" "timeupdated" "1700000001" "manifest" "2" }
                }
            }
            """);
        var content = Path.Combine(workshop, "content", "105600", "1");
        Directory.CreateDirectory(content);
        File.WriteAllBytes(Path.Combine(content, "mod.bin"), new byte[6]);
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync(
            "--json", "steam", "workshop", "105600", "--verify");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var payload = Payload(run.StandardOutput);
        payload.GetProperty("verified").GetBoolean().Should().BeTrue();
        var items = payload.GetProperty("items").EnumerateArray().ToArray();
        items.Should().HaveCount(2);
        items.Single(item => item.GetProperty("itemId").GetUInt64() == 1)
            .GetProperty("integrity").GetString().Should().Be("complete");
        items.Single(item => item.GetProperty("itemId").GetUInt64() == 2)
            .GetProperty("integrity").GetString().Should().Be("missing");

        var text = await host.RunAsync("steam", "workshop", "105600", "--verify");
        text.StandardOutput.Should().Contain("complete").And.Contain("missing");
    }

    [Fact]
    public async Task WorkshopDownloadRequestsSteamAndVerifiesSettledContent()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 294100, "RimWorld", "RimWorld");
        var workshop = Path.Combine(steamRoot, "steamapps", "workshop");
        Directory.CreateDirectory(Path.Combine(workshop, "content", "294100"));
        File.WriteAllText(
            Path.Combine(workshop, "appworkshop_294100.acf"),
            """
            "AppWorkshop"
            {
                "appid" "294100"
                "WorkshopItemsInstalled"
                {
                    "123456" { "size" "5" "timeupdated" "1700000000" "manifest" "1" }
                }
            }
            """);
        var environment = SteamEnvironment.Discover(
            [294100], new SteamDiscoveryOptions(Root: steamRoot));
        environment.Should().NotBeNull();
        var runner = new WritingWorkshopRunner(environment!, 294100, 123456, "hello");
        var catalog = new SteamCatalog(
            environment!,
            new SteamClient(environment!, runner),
            new SteamDiscoveryReport(steamRoot, [steamRoot], [steamRoot], "test"));

        var view = await catalog.DownloadWorkshopAsync(
            294100, [123456], force: false, verify: true,
            TimeSpan.FromSeconds(5), CancellationToken.None);

        runner.Calls.Should().Be(1);
        view.AppId.Should().Be(294100u);
        view.Requested.Should().BeTrue();
        view.Verified.Should().BeTrue();
        var item = view.Items.Should().ContainSingle().Subject;
        item.ItemId.Should().Be(123456ul);
        item.Settled.Should().BeTrue();
        item.AlreadyPresent.Should().BeFalse();
        item.ActualBytes.Should().Be(5);
        item.Integrity.Should().Be(SteamWorkshopIntegrityState.Complete);
        item.Path.Should().NotBeNull();
    }

    [Fact]
    public async Task WorkshopDownloadIsAPreviewWithoutConsent()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 294100, "RimWorld", "RimWorld");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync(
            "--json", "steam", "workshop", "download", "294100", "123,456");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var payload = Payload(run.StandardOutput);
        payload.GetProperty("requested").GetBoolean().Should().BeFalse();
        payload.GetProperty("items").GetArrayLength().Should().Be(2);
        var text = await host.RunAsync(
            "steam", "workshop", "download", "294100", "123,456");
        text.StandardOutput.Should().Contain("preview")
            .And.Contain("--allow-launch");
    }

    [Fact]
    public async Task WorkshopDownloadWithConsentWaitsForSettledContent()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 294100, "RimWorld", "RimWorld");
        var workshop = Path.Combine(steamRoot, "steamapps", "workshop");
        var content = Path.Combine(workshop, "content", "294100");
        Directory.CreateDirectory(content);
        File.WriteAllText(
            Path.Combine(workshop, "appworkshop_294100.acf"),
            """
            "AppWorkshop"
            {
                "appid" "294100"
                "WorkshopItemsInstalled"
                {
                    "123" { "size" "5" "timeupdated" "1700000000" "manifest" "1" }
                }
            }
            """);
        var environment = SteamEnvironment.Discover(
            [294100], new SteamDiscoveryOptions(Root: steamRoot));
        environment.Should().NotBeNull();
        var runner = new WritingWorkshopRunner(environment!, 294100, 123, "hello");
        var catalog = new SteamCatalog(
            environment!,
            new SteamClient(environment!, runner),
            new SteamDiscoveryReport(steamRoot, [steamRoot], [steamRoot], "test"));
        var operations = new SteamOperations(catalog);

        var result = await operations.ExecuteAsync(
            "steam.workshop.download",
            new SteamWorkshopDownloadInput(
                "294100", "123", AllowLaunch: true, Force: false, Verify: true,
                TimeoutSeconds: 5),
            new NoContext(),
            CancellationToken.None);

        result.Succeeded.Should().BeTrue(string.Join("; ", result.Fields));
        runner.Calls.Should().Be(1);
        var view = result.Payload.Should().BeOfType<SteamWorkshopDownloadView>().Subject;
        view.Requested.Should().BeTrue();
        var item = view.Items.Should().ContainSingle().Subject;
        item.Settled.Should().BeTrue();
        item.Integrity.Should().Be(SteamWorkshopIntegrityState.Complete);
    }

    [Fact]
    public async Task StatusAndListReportSteamTransferProgress()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(
            steamRoot, 105600, "Terraria", "Terraria", stateFlags: 256,
            extraAcf: """
                "TargetBuildID" "26751477"
                "SizeOnDisk" "4096"
                "BytesToDownload" "1024"
                "BytesDownloaded" "256"
                "BytesToStage" "2048"
                "BytesStaged" "512"
                """);
        await using var host = await StartAsync(steamRoot);

        var status = await host.RunAsync("--json", "steam", "status", "Terraria");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var payload = Payload(status.StandardOutput);
        payload.GetProperty("transfer").GetProperty("percent").GetInt32().Should().Be(25);
        payload.GetProperty("sizeOnDisk").GetInt64().Should().Be(4096);
        payload.GetProperty("targetBuildId").GetString().Should().Be("26751477");

        var list = await host.RunAsync("--json", "steam", "list", "--all");
        var app = Payload(list.StandardOutput).EnumerateArray().Single();
        app.GetProperty("transferPercent").GetInt32().Should().Be(25);

        var text = await host.RunAsync("steam", "status", "Terraria");
        text.StandardOutput.Should().Contain("25%").And.Contain("Target build");
    }

    [Fact]
    public async Task StatusAndListReportInstalledDepotsAndDlcApps()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(
            steamRoot, 203770, "Stellaris", "Stellaris",
            extraAcf: """
                "InstalledDepots"
                {
                    "203771" { "manifest" "1" "size" "1024" }
                    "210897" { "manifest" "2" "size" "2048" "dlcappid" "210897" }
                    "592800" { "manifest" "3" "size" "4096" "dlcappid" "592800" }
                }
                "SharedDepots"
                {
                    "228986" "228980"
                }
                """);
        await using var host = await StartAsync(steamRoot);

        var status = await host.RunAsync("--json", "steam", "status", "Stellaris");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var payload = Payload(status.StandardOutput);
        var depots = payload.GetProperty("installedDepots");
        depots.GetArrayLength().Should().Be(3);
        depots.EnumerateArray()
            .Single(depot => depot.GetProperty("depotId").GetUInt32() == 210897u)
            .GetProperty("dlcAppId").GetUInt32().Should().Be(210897u);
        payload.GetProperty("sharedDepots").GetArrayLength().Should().Be(1);
        payload.GetProperty("sharedDepots")[0].GetProperty("appId").GetUInt32()
            .Should().Be(228980u);
        payload.GetProperty("dlcAppIds").EnumerateArray().Select(id => id.GetUInt32())
            .Should().Equal(210897u, 592800u);

        var list = await host.RunAsync("--json", "steam", "list");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var app = Payload(list.StandardOutput).EnumerateArray().Single();
        app.GetProperty("installedDepots").GetArrayLength().Should().Be(3);
        app.GetProperty("sharedDepots").GetArrayLength().Should().Be(1);
        app.GetProperty("dlcAppIds").GetArrayLength().Should().Be(2);

        var text = await host.RunAsync("steam", "status", "Stellaris");
        text.StandardOutput.Should().Contain("DLC apps")
            .And.Contain("210897")
            .And.Contain("592800")
            .And.Contain("Installed depots")
            .And.Contain("Shared depots");
    }

    [Fact]
    public async Task CorruptFilesPointToRepairRatherThanPlay()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria", stateFlags: 32);
        await using var host = await StartAsync(steamRoot);

        var card = await (await host.ListGamesAsync()).Single().InspectAsync();
        card.Ready.Should().BeFalse();
        card.InstallState.Should().Be(LauncherGameInstallState.FilesCorrupt);
        card.Next.Should().Be("rl steam install 105600 --allow-launch");

        var play = await host.RunAsync("steam", "play", "105600", "--allow-launch");
        play.Succeeded.Should().BeFalse();
        play.StandardOutput.Should().Contain("steam.files-corrupt");
    }

    [Fact]
    public async Task LauncherCardCarriesCachedArtwork()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var cache = Path.Combine(steamRoot, "appcache", "librarycache", "105600", "hash");
        var logo = Path.Combine(cache, "logo.png");
        SteamArtImages.WritePng(logo, 640, 360, SteamArtImages.Pattern.Wordmark);
        var cover = Path.Combine(cache, "library_600x900.jpg");
        var hero = Path.Combine(cache, "library_hero.jpg");
        SteamArtImages.WritePng(cover, 300, 450);
        SteamArtImages.WritePng(hero, 640, 206);
        SteamArtImages.WriteJpeg(Path.Combine(cache, "0f1e2d3c.jpg"), 32, 32);
        await using var host = await StartAsync(steamRoot);

        var state = await (await host.ListGamesAsync()).Single().InspectAsync();

        state.Image.Should().NotBeNull();
        state.Image!.Source.Should().Be(cover);
        state.Image.Role.Should().Be(ImageRole.Emblem);
        state.Branding!.Logo!.Source.Should().Be(logo);
        state.Branding.Logo.Role.Should().Be(ImageRole.Emblem);
        state.Branding.Backdrop!.Source.Should().Be(hero);
        state.Branding.Backdrop.Role.Should().Be(ImageRole.Generic);
    }

    [Fact]
    public async Task LauncherCardSkipsPlaceholdersAndUsesASquareIconOnlyAsTheLastCover()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2");
        WriteInstalled(steamRoot, 203770, "Crusader Kings II", "Crusader Kings II");
        var terraria = Path.Combine(steamRoot, "appcache", "librarycache", "105600");
        SteamArtImages.WritePng(
            Path.Combine(terraria, "header.jpg"), 460, 215, SteamArtImages.Pattern.Solid);
        SteamArtImages.WritePng(
            Path.Combine(terraria, "library_hero.jpg"), 480, 155, SteamArtImages.Pattern.Checkerboard);
        var terrariaLogo = Path.Combine(terraria, "logo.png");
        SteamArtImages.WritePng(terrariaLogo, 640, 360, SteamArtImages.Pattern.Wordmark);
        var terrariaIcon = Path.Combine(terraria, "0f1e2d3c.jpg");
        SteamArtImages.WriteJpeg(terrariaIcon, 32, 32);
        var portal = Path.Combine(steamRoot, "appcache", "librarycache", "620");
        var portalLogo = Path.Combine(portal, "logo.png");
        SteamArtImages.WritePng(portalLogo, 640, 360, SteamArtImages.Pattern.Wordmark);
        var crusader = Path.Combine(steamRoot, "appcache", "librarycache", "203770");
        var crusaderHeader = Path.Combine(crusader, "library_header.jpg");
        SteamArtImages.WritePng(crusaderHeader, 460, 215);
        SteamArtImages.WritePng(
            Path.Combine(crusader, "logo.png"), 640, 360, SteamArtImages.Pattern.Wordmark);
        await using var host = await StartAsync(steamRoot);

        var cards = (await host.ListGamesAsync()).ToDictionary(game => game.Id);

        var terrariaState = await cards["steam:105600"].InspectAsync();
        terrariaState.Image.Should().Be(new ImageRef(ImageRole.Icon, terrariaIcon));
        terrariaState.Branding!.Logo!.Source.Should().Be(terrariaLogo);
        terrariaState.Branding.Backdrop.Should().BeNull();

        var portalState = await cards["steam:620"].InspectAsync();
        portalState.Image.Should().BeNull();
        portalState.Branding!.Logo!.Source.Should().Be(portalLogo);

        var crusaderState = await cards["steam:203770"].InspectAsync();
        crusaderState.Image!.Source.Should().Be(crusaderHeader);
        crusaderState.Image.Role.Should().Be(ImageRole.Emblem);
    }

    [Fact]
    public async Task LauncherCardRefusesAMappedCompatibilityToolThatIsMissing()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteCompat(steamRoot, 105600, "GE-Proton", installed: false);
        await using var host = await StartAsync(steamRoot);

        var state = await (await host.ListGamesAsync()).Single().InspectAsync();

        state.Ready.Should().BeFalse();
        state.Summary.Should().Contain("GE-Proton").And.Contain("not installed");
        state.Next.Should().Be("rl steam status 105600");
    }

    [Fact]
    public async Task LauncherCardAndPlayCheckTheGlobalCompatibilityDefault()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var config = Path.Combine(steamRoot, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "config.vdf"),
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "0" { "name" "GE-Proton" } } } } } }
            """);
        await using var host = await StartAsync(steamRoot);

        var state = await (await host.ListGamesAsync()).Single().InspectAsync();

        state.Ready.Should().BeFalse();
        state.Summary.Should().Contain("global").And.Contain("GE-Proton");

        var status = await host.RunAsync("--json", "steam", "status", "Terraria");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        Payload(status.StandardOutput).GetProperty("launch")
            .GetProperty("compatToolIsGlobal").GetBoolean().Should().BeTrue();

        var play = await host.RunAsync("steam", "play", "Terraria", "--allow-launch");
        play.Succeeded.Should().BeFalse();
        play.StandardOutput.Should().Contain("steam.compat-tool-missing")
            .And.Contain("global compatibility tool");
    }

    [Fact]
    public async Task StatusExposesCachedArtworkWithoutFetching()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        var cache = Path.Combine(steamRoot, "appcache", "librarycache", "105600");
        var logo = Path.Combine(cache, "logo.png");
        SteamArtImages.WritePng(logo, 640, 360, SteamArtImages.Pattern.Wordmark);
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
    public async Task RecognizesASteamLinuxRuntimeToolAndAFlatpakCustomTool()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        Directory.CreateDirectory(Path.Combine(
            steamRoot, "steamapps", "common", "SteamLinuxRuntime_sniper"));
        WriteCompat(steamRoot, 105600, "steamlinuxruntime_sniper", installed: false);
        await using var host = await StartAsync(steamRoot);
        var state = await (await host.ListGamesAsync()).Single().InspectAsync();
        state.Ready.Should().BeTrue();
        state.Summary.Should().NotContain("not installed");

        var flatpakRoot = Path.Combine(
            _root, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam");
        Directory.CreateDirectory(Path.Combine(flatpakRoot, "steamapps"));
        WriteInstalled(flatpakRoot, 105600, "Terraria", "Terraria");
        Directory.CreateDirectory(Path.Combine(
            _root, ".var", "app", "com.valvesoftware.Steam", "data", "Steam",
            "compatibilitytools.d", "GE-Proton9-20"));
        Directory.CreateDirectory(Path.Combine(flatpakRoot, "config"));
        File.WriteAllText(
            Path.Combine(flatpakRoot, "config", "config.vdf"),
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "105600" { "name" "GE-Proton9-20" } } } } } }
            """);
        var flatpakOptions = new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = flatpakRoot,
                ["RL_STEAM_HOME"] = _root,
            }).WithSettings(["RL_STEAM_ROOT", "RELIB_STEAM_ROOT", "RL_STEAM_HOME"]);
        await using var flatpakHost = await ModuleTestHost.StartAsync(
            new SteamModule(),
            new ModuleTestHostOptions
            {
                Services = new ModuleServices(),
                Configuration = flatpakOptions.Configuration,
                Settings = ["RL_STEAM_ROOT", "RELIB_STEAM_ROOT", "RL_STEAM_HOME"],
            });
        var flatpakState = await (await flatpakHost.ListGamesAsync()).Single().InspectAsync();
        flatpakState.Ready.Should().BeTrue();
        flatpakState.Summary.Should().NotContain("not installed");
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
        WriteCompat(steamRoot, 105600, "GE-Proton", installed: false);
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("steam", "play", "Terraria", "--allow-launch");

        run.Succeeded.Should().BeFalse();
        run.StandardOutput.Should().Contain("steam.compat-tool-missing");
    }

    [Fact]
    public async Task DoctorReportsDiscoveryWithoutStartingSteam()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        await using var host = await StartAsync(steamRoot);

        var run = await host.RunAsync("--json", "steam", "doctor");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var payload = Payload(run.StandardOutput);
        payload.GetProperty("discovery").GetProperty("root").GetString().Should()
            .Be(steamRoot);
        payload.GetProperty("apps").GetInt32().Should().Be(1);
        payload.GetProperty("games").GetInt32().Should().Be(1);
        payload.GetProperty("client").GetProperty("running").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task DoctorFindsMissingWorkshopContentAndSharedDepotOwners()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(
            steamRoot, 105600, "Terraria", "Terraria",
            extraAcf: """
                "SharedDepots"
                {
                    "228986" "228980"
                }
                """);
        var workshop = Path.Combine(steamRoot, "steamapps", "workshop");
        Directory.CreateDirectory(workshop);
        File.WriteAllText(
            Path.Combine(workshop, "appworkshop_105600.acf"),
            """
            "AppWorkshop"
            {
                "appid" "105600"
                "WorkshopItemsInstalled"
                {
                    "7" { "size" "3" "timeupdated" "1700000000" "manifest" "1" }
                }
            }
            """);
        await using var host = await StartAsync(steamRoot);

        var probe = host.DoctorProbes.Should().ContainSingle().Subject;
        var findings = await probe.InspectAsync();

        findings.Should().Contain(finding =>
            finding.Code == "steam.workshop-content-missing"
            && finding.Details!["items"] == "7");
        findings.Should().Contain(finding =>
            finding.Code == "steam.shared-depot-owner-missing"
            && finding.Details!["owners"] == "228980");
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

    [Fact]
    public async Task RegisteredSurfaceListsInstalledGamesWithExistingCardLinks()
    {
        var steamRoot = Path.Combine(_root, "steam");
        WriteInstalled(steamRoot, 105600, "Terraria", "Terraria");
        WriteInstalled(steamRoot, 620, "Portal 2", "Portal 2");
        WriteInstalled(steamRoot, 9, "Proton Experimental", "Proton - Experimental");
        var config = Path.Combine(steamRoot, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "loginusers.vdf"),
            """
            "users"
            {
                "76561198000000000"
                {
                    "AccountName" "secret-account"
                    "PersonaName" "Secret Persona"
                    "MostRecent" "1"
                }
            }
            """);
        await using var host = await StartAsync(steamRoot);

        var provider = SurfaceOf(host);
        var surface = await provider.ReadAsync(CancellationToken.None);

        surface.Id.Should().Be("steam.status");
        surface.Version.Should().Be(1);
        surface.Catalog.Should().BeNull();
        surface.Mounts.Should().NotBeNull();
        var mounts = surface.Mounts!;
        mounts.Select(mount => mount.Id).Should().OnlyHaveUniqueItems();
        var sidebar = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.Sidebar).Subject;
        sidebar.Title.Should().Be("Steam");
        sidebar.Glyph.Should().NotBeNull();
        sidebar.Glyph!.Name.Should().Be("Store");
        sidebar.SectionId.Should().BeNull();
        sidebar.HiddenByDefault.Should().BeFalse();
        var group = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.Group).Subject;
        group.Title.Should().Be("Installed games");
        group.SectionId.Should().Be("steam.games");
        group.HiddenByDefault.Should().BeTrue();
        var workspace = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.Game).Subject;
        workspace.SectionId.Should().Be("steam.games");
        workspace.HiddenByDefault.Should().BeFalse();
        surface.Sections.Select(section => section.Id).Should()
            .Equal("steam.status", "steam.games");
        var statusItems = surface.Sections.Single(section => section.Id == "steam.status").Items;
        statusItems.Should().Contain(item =>
            item.Id == "steam.client" && item.Subtitle == "Available");
        statusItems.Should().Contain(item =>
            item.Id == "steam.games-count" && item.Subtitle == "2");

        var gameItems = surface.Sections.Single(section => section.Id == "steam.games").Items;
        gameItems.Select(item => item.Title).Should().Equal("Portal 2", "Terraria");
        gameItems.Select(item => item.GameId).Should().Equal("steam:620", "steam:105600");
        gameItems.Should().OnlyContain(item => item.Subtitle == "installed");
        var cardIds = (await host.ListGamesAsync()).Select(game => game.Id).ToHashSet(
            StringComparer.Ordinal);
        cardIds.Should().BeEquivalentTo("steam:620", "steam:105600");
        gameItems.Select(item => item.GameId!).Should().OnlyContain(id => cardIds.Contains(id));

        var visibleText = string.Join(
            " ",
            surface.Sections.SelectMany(section => section.Items).SelectMany(item => new[]
            {
                item.Id,
                item.Title,
                item.Subtitle ?? string.Empty,
            }));
        visibleText.Should().NotContain(steamRoot)
            .And.NotContain("Proton")
            .And.NotContain("secret-account")
            .And.NotContain("Secret Persona");

        var edit = () => provider.EditAsync(
            new SurfaceEdit("steam.status", SurfaceEditKinds.SetFavorite)
            {
                ItemId = "steam:105600",
                Value = true,
            },
            CancellationToken.None);
        await edit.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task RegisteredSurfaceIsReadableWithoutAClientOrInstalledGames()
    {
        var absentRoot = Path.Combine(_root, "absent-steam");
        await using (var absent = await StartAsync(absentRoot))
        {
            var surface = await SurfaceOf(absent).ReadAsync(CancellationToken.None);
            surface.Id.Should().Be("steam.status");
            surface.Catalog.Should().BeNull();
            surface.Mounts.Should().NotBeNull();
            surface.Mounts!.Should().Contain(mount =>
                mount.Slot == SurfaceSlots.Sidebar
                && mount.Glyph != null
                && mount.Glyph.Name == "Store");
            surface.Mounts!.Should().Contain(mount =>
                mount.Slot == SurfaceSlots.Group
                && mount.SectionId == "steam.games"
                && mount.HiddenByDefault);
            var items = surface.Sections.SelectMany(section => section.Items).ToArray();
            items.Should().Contain(item =>
                item.Id == "steam.client" && item.Subtitle == "Not found");
            items.Should().Contain(item => item.Id == "steam.no-games" && item.GameId == null);
            items.Should().OnlyContain(item => item.GameId == null);
        }

        var toolOnlyRoot = Path.Combine(_root, "steam-tools-only");
        WriteInstalled(toolOnlyRoot, 9, "Proton Experimental", "Proton - Experimental");
        await using (var toolOnly = await StartAsync(toolOnlyRoot))
        {
            var surface = await SurfaceOf(toolOnly).ReadAsync(CancellationToken.None);
            var items = surface.Sections.SelectMany(section => section.Items).ToArray();
            items.Should().Contain(item =>
                item.Id == "steam.client" && item.Subtitle == "Available");
            items.Should().Contain(item => item.Id == "steam.no-games" && item.GameId == null);
            items.Should().OnlyContain(item => item.GameId == null);
        }
    }

    private static IModuleSurfaceProvider SurfaceOf(ModuleTestHost host) =>
        host.Services.Find<IModuleSurfaceRegistry>()!.Snapshot()
            .Should().ContainSingle(registration => registration.Provider is SteamSurfaceProvider)
            .Which.Provider;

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

    private static ModuleOptions Options(string steamRoot) =>
        new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            })
            .WithSettings(["RL_STEAM_ROOT", "RELIB_STEAM_ROOT", "RL_STEAM_HOME"]);

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").Clone();
    }

    private static void WriteInstalled(
        string root,
        uint appId,
        string name,
        string installDirectory,
        int stateFlags = 4,
        bool createDirectory = true,
        string extraAcf = "")
    {
        var steamApps = Path.Combine(root, "steamapps");
        var game = Path.Combine(steamApps, "common", installDirectory);
        if (createDirectory)
            Directory.CreateDirectory(game);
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
            {{extraAcf}}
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

    private sealed class NoContext : IExecutionContext
    {
        public PluginId Caller => new("re.module.steam.tests");

        public Microsoft.Extensions.Logging.ILogger Log => null!;

        public IJobs Jobs => null!;

        public IPrompt Prompt => null!;

        public IServiceProvider Services => null!;
    }

    private sealed class WritingWorkshopRunner(
        SteamEnvironment environment,
        uint appId,
        ulong itemId,
        string content) : ISteamCommandRunner
    {
        public int Calls { get; private set; }

        public Task<SteamCommandResult> RunAsync(
            SteamCommandSpec spec,
            CancellationToken ct)
        {
            Calls++;
            spec.Arguments.Should().Contain("+workshop_download_item");
            var contentRoot = environment.WorkshopContent(appId)
                ?? throw new InvalidOperationException("The Workshop content root is missing.");
            var itemRoot = Path.Combine(
                contentRoot, itemId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(itemRoot);
            File.WriteAllText(Path.Combine(itemRoot, "About.xml"), content);
            return Task.FromResult(new SteamCommandResult(true, null, string.Empty, string.Empty));
        }
    }
}
