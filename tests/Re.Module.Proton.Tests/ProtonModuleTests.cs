using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Proton.Compatibility;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Steam;
using Re.Testing;

namespace Re.Module.Proton.Tests;

public sealed class ProtonModuleTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-proton-module-tests", Guid.NewGuid().ToString("n"));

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
    public void ConformancePassesAndDeclaresEveryUseCase()
    {
        var services = new ModuleServices();
        services.Provide(Options(Path.Combine(_root, "missing-steam")));

        var report = ModuleConformance.Inspect(new ProtonModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
        report.Commands.Select(type => type.GetCustomAttributes(
                typeof(CommandAttribute), false).Cast<CommandAttribute>().Single().Id)
            .Should().BeEquivalentTo(
            [
                "re.product/proton.list",
                "re.product/proton.catalog",
                "re.product/proton.catalog.refresh",
                "re.product/proton.catalog.reset",
                "re.product/proton.cache.clean",
                "re.product/proton.install",
                "re.product/proton.update",
                "re.product/proton.remove",
                "re.product/proton.games",
                "re.product/proton.use",
                "re.product/proton.default",
                "re.product/proton.reset",
                "re.product/proton.options",
            ]);
    }

    [Fact]
    public void RegistersCompatibilityCommandsWhenTheLibraryIsPresent()
    {
        var services = new ModuleServices();
        services.Provide(Options(Path.Combine(_root, "missing-steam")));
        services.Provide<IStore>(new InMemoryStore());
        services.Provide<ILibraryRecipeAuthority>(new StubRecipeAuthority());

        var report = ModuleConformance.Inspect(new ProtonModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
        report.Commands.Select(type => type.GetCustomAttributes(
                typeof(CommandAttribute), false).Cast<CommandAttribute>().Single().Id)
            .Should().Contain("re.product/library.component.list")
            .And.Contain("re.product/proton.options");
    }

    [Fact]
    public async Task ListFindsSteamAndCustomTools()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Proton11-16"), "GE-Proton11-16");
        await using var host = await StartAsync(steam, tools);

        var run = await host.RunAsync("--json", "proton", "list");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var payload = Payload(run.StandardOutput);
        payload.GetProperty("steamFound").GetBoolean().Should().BeTrue();
        var items = payload.GetProperty("tools").EnumerateArray().ToArray();
        items.Should().Contain(item =>
            item.GetProperty("name").GetString() == "GE-Proton11-16"
            && item.GetProperty("source").GetString() == "custom");
        var text = await host.RunAsync("proton", "list");
        text.StandardOutput.Should().Contain("GE-Proton11-16");
    }

    [Fact]
    public async Task SteamBuiltInProtonUsesTheInstallDirectoryIdentity()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 1493710, "Proton Experimental", "Proton - Experimental");
        WriteTool(
            Path.Combine(steam, "steamapps", "common", "Proton - Experimental"),
            "experimental-11.0");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        await using var host = await StartAsync(steam, tools);

        var run = await host.RunAsync("--json", "proton", "list");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var item = Payload(run.StandardOutput).GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("source").GetString() == "steam");
        item.GetProperty("name").GetString().Should().Be("Proton - Experimental");
        item.GetProperty("mappingName").GetString().Should().Be("proton_experimental");
    }

    [Theory]
    [InlineData("Proton - Experimental", "proton_experimental")]
    [InlineData("Proton Hotfix", "proton_hotfix")]
    [InlineData("Proton 9.0", "proton_9")]
    [InlineData("Proton 6.3", "proton_63")]
    [InlineData("Proton 10.0", "proton_10")]
    [InlineData("GE-Proton11-16", "GE-Proton11-16")]
    public void MappingNamesFollowSteamIdentifiers(string folder, string expected) =>
        ProtonDiscovery.MappingName(folder).Should().Be(expected);

    [Fact]
    public void ComponentCatalogSeparatesStableAndPreviewChannels()
    {
        var path = Path.Combine(_root, "component-catalog.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "dxvk-stable",
                        kind = "dxvk",
                        version = "1.0.0",
                        url = new Uri(Path.Combine(_root, "stable.tar.gz")).AbsoluteUri,
                        hash = new string('a', 64),
                        hashAlgorithm = "sha256",
                        bytes = 1L,
                        channel = "stable",
                    },
                    new
                    {
                        id = "dxvk-preview",
                        kind = "dxvk",
                        version = "2.0.0",
                        url = new Uri(Path.Combine(_root, "preview.tar.gz")).AbsoluteUri,
                        hash = new string('b', 64),
                        hashAlgorithm = "sha256",
                        bytes = 1L,
                        channel = "preview",
                    },
                },
            }));
        var options = new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_COMPONENTS_CATALOG"] = path,
            }).WithSettings(["RL_COMPONENTS_CATALOG"]);

        ComponentCatalogLoader.Resolve(options, "dxvk", "stable")!.Id
            .Should().Be("dxvk-stable");
        ComponentCatalogLoader.Resolve(options, "dxvk", "preview")!.Id
            .Should().Be("dxvk-preview");
        ComponentCatalogLoader.Resolve(options, "dxvk")!.Id
            .Should().Be("dxvk-preview");
        Action missing = () => ComponentCatalogLoader.Resolve(options, "dxvk-stable", "preview");
        missing.Should().Throw<ComponentException>();
    }

    [Fact]
    public async Task InstallAndMapAFileArchive()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var state = Path.Combine(_root, "state");
        var cache = Path.Combine(_root, "cache");
        var archive = Path.Combine(_root, "GE-Test.tar.gz");
        WriteArchive(archive);
        var hash = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(archive)))
            .ToLowerInvariant();
        var catalog = Path.Combine(_root, "catalog.json");
        File.WriteAllText(
            catalog,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-test",
                        displayName = "GE-Test",
                        folder = "GE-Test",
                        channel = "stable",
                        version = "GE-Test",
                        url = new Uri(archive).AbsoluteUri,
                        sha512 = hash,
                        bytes = new FileInfo(archive).Length,
                        provider = "ge-test",
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state, cache, catalog);

        var latest = await host.RunAsync(
            "--json", "proton", "install", "latest", "--provider", "ge-test", "--channel", "stable");
        latest.Succeeded.Should().BeTrue(latest.StandardOutput + latest.StandardError);
        Payload(latest.StandardOutput).GetProperty("id").GetString().Should().Be("ge-test");

        var install = await host.RunAsync("--json", "proton", "install", "ge-test", "--yes");

        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);
        File.Exists(Path.Combine(tools, "GE-Test", "proton")).Should().BeTrue();
        var tool = Path.Combine(tools, "GE-Test");
        Directory.Exists(tool).Should().BeTrue();

        var use = await host.RunAsync(
            "--json", "proton", "use", "105600", "GE-Test", "--yes");
        use.Succeeded.Should().BeTrue(use.StandardOutput + use.StandardError);
        var usePayload = Payload(use.StandardOutput);
        var useItem = usePayload.GetProperty("items").EnumerateArray().Single();
        useItem.GetProperty("changed").GetBoolean().Should().BeTrue();
        useItem.GetProperty("backupPath").GetString().Should().NotBeNull();
        File.ReadAllText(Path.Combine(steam, "config", "config.vdf"))
            .Should().Contain("\"name\" \"GE-Test\"");

        var games = await host.RunAsync("--json", "proton", "games");
        games.Succeeded.Should().BeTrue(games.StandardOutput + games.StandardError);
        var game = Payload(games.StandardOutput).GetProperty("games")
            .EnumerateArray().Single();
        game.GetProperty("compatTool").GetString().Should().Be("GE-Test");
        game.GetProperty("global").GetBoolean().Should().BeFalse();

        var reset = await host.RunAsync(
            "--json", "proton", "reset", "105600", "--yes");
        reset.Succeeded.Should().BeTrue(reset.StandardOutput + reset.StandardError);
        Payload(reset.StandardOutput).GetProperty("items").EnumerateArray().Single()
            .GetProperty("changed").GetBoolean().Should().BeTrue();
        File.ReadAllText(Path.Combine(steam, "config", "config.vdf"))
            .Should().NotContain("\"105600\"");

        var remove = await host.RunAsync("--json", "proton", "remove", "ge-test", "--yes");
        remove.Succeeded.Should().BeTrue(remove.StandardOutput + remove.StandardError);
        Directory.Exists(tool).Should().BeFalse();
    }

    [Fact]
    public async Task BatchMappingWritesEveryApp()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteInstalled(steam, 413150, "Stardew Valley", "Stardew Valley");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test"), "GE-Test");
        await using var host = await StartAsync(steam, tools);

        var use = await host.RunAsync(
            "--json", "proton", "use", "105600,413150", "GE-Test", "--yes");

        use.Succeeded.Should().BeTrue(use.StandardOutput + use.StandardError);
        var items = Payload(use.StandardOutput).GetProperty("items").EnumerateArray().ToArray();
        items.Should().HaveCount(2);
        items.Should().OnlyContain(item => item.GetProperty("changed").GetBoolean());
        var config = File.ReadAllText(Path.Combine(steam, "config", "config.vdf"));
        config.Should().Contain("\"105600\"").And.Contain("\"413150\"");
    }

    [Fact]
    public async Task LaunchOptionsReadWriteAndClear()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteLocalConfig(steam, "12345", 105600, "-old-option");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        await using var host = await StartAsync(steam, tools);

        var read = await host.RunAsync("--json", "proton", "options", "105600");
        read.Succeeded.Should().BeTrue(read.StandardOutput + read.StandardError);
        var readItem = Payload(read.StandardOutput).GetProperty("items")
            .EnumerateArray().Single();
        readItem.GetProperty("before").GetString().Should().Be("-old-option");
        readItem.GetProperty("changed").GetBoolean().Should().BeFalse();

        var write = await host.RunAsync(
            "--json", "proton", "options", "105600", "--options", "-force-vulkan", "--yes");
        write.Succeeded.Should().BeTrue(write.StandardOutput + write.StandardError);
        var writeItem = Payload(write.StandardOutput).GetProperty("items")
            .EnumerateArray().Single();
        writeItem.GetProperty("after").GetString().Should().Be("-force-vulkan");
        writeItem.GetProperty("backupPath").GetString().Should().NotBeNull();
        File.ReadAllText(Path.Combine(
                steam, "userdata", "12345", "config", "localconfig.vdf"))
            .Should().Contain("-force-vulkan");

        var clear = await host.RunAsync(
            "--json", "proton", "options", "105600", "--clear", "--yes");
        clear.Succeeded.Should().BeTrue(clear.StandardOutput + clear.StandardError);
        File.ReadAllText(Path.Combine(
                steam, "userdata", "12345", "config", "localconfig.vdf"))
            .Should().NotContain("-force-vulkan");
    }

    [Fact]
    public async Task RemoveRequiresConsentForLiveMappings()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test"), "GE-Test");
        var state = Path.Combine(_root, "state");
        await using var host = await StartAsync(steam, tools, state);

        var use = await host.RunAsync(
            "--json", "proton", "use", "105600", "GE-Test", "--yes");
        use.Succeeded.Should().BeTrue(use.StandardOutput + use.StandardError);
        var fakeRecord = Path.Combine(state, "managed.json");
        Directory.CreateDirectory(state);
        File.WriteAllText(
            fakeRecord,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                tools = new[]
                {
                    new
                    {
                        id = "ge-test",
                        folder = "GE-Test",
                        version = "GE-Test",
                        url = "file:///unused",
                        sha512 = "",
                        bytes = 0,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(tools, "GE-Test"),
                    },
                },
            }));

        var refused = await host.RunAsync("--json", "proton", "remove", "ge-test", "--yes");
        refused.Succeeded.Should().BeFalse();
        refused.StandardOutput.Should().Contain("--clear-mapping");

        var removed = await host.RunAsync(
            "--json", "proton", "remove", "ge-test", "--clear-mapping", "--yes");
        removed.Succeeded.Should().BeTrue(removed.StandardOutput + removed.StandardError);
        File.ReadAllText(Path.Combine(steam, "config", "config.vdf"))
            .Should().NotContain("GE-Test");
    }

    [Fact]
    public void EmbeddedCatalogPinsDistinctGeProtonBuilds()
    {
        var catalog = new ProtonCatalog(Options(Path.Combine(_root, "missing-steam")));

        catalog.Source.Should().Be("pinned");
        catalog.Entries.Should().HaveCount(17);
        catalog.Entries.Select(entry => entry.Id).Should().OnlyHaveUniqueItems();
        catalog.Entries[0].Id.Should().Be("ge-proton-11-18");
        catalog.Entries.Select(entry => entry.Provider).Distinct().Should().BeEquivalentTo(
            ["proton-ge", "proton-cachyos", "dw-proton", "proton-wineland",
                "proton-em", "proton-rtsp", "luxtorpeda"]);
        catalog.Entries.All(entry =>
            entry.Channel is "stable" or "preview"
            && entry.Bytes > 0
            && entry.Sha512.Length == 128
            && entry.Sha512.All(Uri.IsHexDigit)
            && Uri.TryCreate(entry.Url, UriKind.Absolute, out _)).Should().BeTrue();
        catalog.LatestFor("proton-cachyos", "preview")!.Channel.Should().Be("preview");

        var ge = catalog.Entries.Where(entry => entry.Provider == "proton-ge").ToArray();
        ge.Should().HaveCount(10);
        ge.Should().OnlyContain(entry => entry.Channel == "stable" && entry.Version == entry.Folder);
        var latest = ge[0];
        var current = new ProtonManagedTool(
            latest.Id, latest.Folder, latest.Version, latest.Url, latest.Sha512,
            latest.Bytes, DateTimeOffset.UnixEpoch, Path.Combine(_root, latest.Folder));
        catalog.UpdateAvailable(current).Should().BeFalse();
        var oldest = ge[^1];
        var stale = current with
        {
            Id = oldest.Id,
            Folder = oldest.Folder,
            Version = oldest.Version,
            Sha512 = oldest.Sha512,
        };
        catalog.UpdateAvailable(stale).Should().BeTrue();
    }

    [Fact]
    public async Task CatalogAndDoctorExposeLocalEvidence()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        await using var host = await StartAsync(steam, tools);

        var catalog = await host.RunAsync("--json", "proton", "catalog");
        catalog.Succeeded.Should().BeTrue(catalog.StandardOutput + catalog.StandardError);
        Payload(catalog.StandardOutput).GetProperty("entries").EnumerateArray().Should()
            .Contain(entry => entry.GetProperty("id").GetString() == "ge-proton-11-16");

        var preview = await host.RunAsync(
            "--json", "proton", "catalog", "--provider", "proton-cachyos", "--channel", "preview");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewEntry = Payload(preview.StandardOutput).GetProperty("entries")
            .EnumerateArray().Single();
        previewEntry.GetProperty("provider").GetString().Should().Be("proton-cachyos");
        previewEntry.GetProperty("channel").GetString().Should().Be("preview");

        var probe = host.DoctorProbes.Should().ContainSingle().Subject;
        var findings = await probe.InspectAsync();
        findings.Should().Contain(finding => finding.Code == ProtonDoctorProbe.NoTools);
    }

    [Fact]
    public async Task RegisterDoesNotScanSteamManifestsEagerly()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        await using var host = await StartAsync(steam, tools);

        WriteInstalled(steam, 777, "Registered Later", "RegisteredLater");
        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: steam, Home: _root));

        environment.Should().NotBeNull();
        environment!.FindApp(777).Should().NotBeNull(
            "registration must not trigger a cached manifest scan before commands run");
    }

    [Fact]
    public async Task RegisterDoesNotReadTheCatalogEagerly()
    {
        var steam = Path.Combine(_root, "steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        Directory.CreateDirectory(_root);
        var broken = Path.Combine(_root, "broken-catalog.json");
        File.WriteAllText(broken, "{not-json");
        await using var host = await StartAsync(steam, tools, catalog: broken);

        var run = await host.RunAsync("--json", "proton", "catalog");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain("catalog");
    }

    [Fact]
    public async Task MissingSteamIsAWarningInTheDoctor()
    {
        var options = Options(Path.Combine(_root, "missing-steam"));
        var catalog = new ProtonCatalog(options);
        var state = new ProtonStateStore(options);
        var discovery = new ProtonDiscovery(null, string.Empty, state.Read(), catalog);

        var findings = await new ProtonDoctorProbe(null, discovery, catalog, state)
            .InspectAsync();

        findings.Should().ContainSingle()
            .Which.Code.Should().Be(ProtonDoctorProbe.SteamMissing);
    }

    [Fact]
    public async Task UpdateTargetsTheProvidersStableChannel()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Proton11-16"), "GE-Proton11-16");
        var state = Path.Combine(_root, "state");
        Directory.CreateDirectory(state);
        File.WriteAllText(
            Path.Combine(state, "managed.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                tools = new[]
                {
                    new
                    {
                        id = "ge-proton-11-16",
                        folder = "GE-Proton11-16",
                        version = "GE-Proton11-16",
                        url = new Uri(Path.Combine(_root, "old.tar.gz")).AbsoluteUri,
                        sha512 = new string('a', 128),
                        bytes = 0L,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(tools, "GE-Proton11-16"),
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state);

        var update = await host.RunAsync(
            "--json", "proton", "update", "--id", "ge-proton-11-16", "--check");

        update.Succeeded.Should().BeTrue(update.StandardOutput + update.StandardError);
        var detail = Payload(update.StandardOutput).GetProperty("items").EnumerateArray()
            .Single().GetProperty("detail").GetString();
        detail.Should().Contain("GE-Proton11-18").And.Contain("proton-ge")
            .And.NotContain("Proton-CachyOS");
    }

    [Fact]
    public async Task UpdateMovesAManagedBuildAndItsMappingToLatest()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test-Old"), "GE-Test-Old");
        var state = Path.Combine(_root, "state");
        Directory.CreateDirectory(state);
        File.WriteAllText(
            Path.Combine(state, "managed.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                tools = new[]
                {
                    new
                    {
                        id = "ge-test-old",
                        provider = "ge-test",
                        channel = "stable",
                        folder = "GE-Test-Old",
                        version = "GE-Test-Old",
                        url = new Uri(Path.Combine(_root, "old.tar.gz")).AbsoluteUri,
                        sha512 = new string('a', 128),
                        bytes = 0L,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(tools, "GE-Test-Old"),
                    },
                },
            }));

        var archive = Path.Combine(_root, "GE-Test-New.tar.gz");
        WriteArchive(archive, "GE-Test-New", "GE-Test-New");
        var hash = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(archive)))
            .ToLowerInvariant();
        var catalog = Path.Combine(_root, "catalog.json");
        File.WriteAllText(
            catalog,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-test-new",
                        provider = "ge-test",
                        displayName = "GE-Test-New",
                        folder = "GE-Test-New",
                        channel = "stable",
                        version = "GE-Test-New",
                        url = new Uri(archive).AbsoluteUri,
                        sha512 = hash,
                        bytes = new FileInfo(archive).Length,
                    },
                    new
                    {
                        id = "ge-test-old",
                        provider = "ge-test",
                        displayName = "GE-Test-Old",
                        folder = "GE-Test-Old",
                        channel = "stable",
                        version = "GE-Test-Old",
                        url = new Uri(Path.Combine(_root, "old.tar.gz")).AbsoluteUri,
                        sha512 = new string('a', 128),
                        bytes = 0L,
                    },
                },
            }));
        await using var host = await StartAsync(
            steam, tools, state, Path.Combine(_root, "cache"), catalog);

        var use = await host.RunAsync(
            "--json", "proton", "use", "105600", "GE-Test-Old", "--yes");
        use.Succeeded.Should().BeTrue(use.StandardOutput + use.StandardError);

        var update = await host.RunAsync(
            "--json", "proton", "update", "--id", "ge-test-old", "--yes");

        update.Succeeded.Should().BeTrue(update.StandardOutput + update.StandardError);
        var item = Payload(update.StandardOutput).GetProperty("items").EnumerateArray().Single();
        item.GetProperty("id").GetString().Should().Be("ge-test-old");
        item.GetProperty("changed").GetBoolean().Should().BeTrue();
        item.GetProperty("detail").GetString().Should().Contain("Migrated 1 Steam mapping(s)");
        Directory.Exists(Path.Combine(tools, "GE-Test-New")).Should().BeTrue();
        Directory.Exists(Path.Combine(tools, "GE-Test-Old")).Should().BeFalse();
        File.ReadAllText(Path.Combine(steam, "config", "config.vdf"))
            .Should().Contain("\"name\" \"GE-Test-New\"")
            .And.NotContain("GE-Test-Old");

        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(state, "managed.json")));
        var managedIds = saved.RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("id").GetString())
            .ToArray();
        managedIds.Should().Contain("ge-test-new").And.NotContain("ge-test-old");
    }

    [Fact]
    public async Task UpdateAllRetiresOldBuildsWhenLatestIsAlreadyInstalled()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test-Old"), "GE-Test-Old");
        WriteTool(Path.Combine(tools, "GE-Test-New"), "GE-Test-New");
        var state = Path.Combine(_root, "state");
        Directory.CreateDirectory(state);
        var latestHash = new string('b', 128);
        File.WriteAllText(
            Path.Combine(state, "managed.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                tools = new object[]
                {
                    new
                    {
                        id = "ge-test-old",
                        provider = "ge-test",
                        channel = "stable",
                        folder = "GE-Test-Old",
                        version = "GE-Test-Old",
                        url = new Uri(Path.Combine(_root, "old.tar.gz")).AbsoluteUri,
                        sha512 = new string('a', 128),
                        bytes = 0L,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(tools, "GE-Test-Old"),
                    },
                    new
                    {
                        id = "ge-test-new",
                        provider = "ge-test",
                        channel = "stable",
                        folder = "GE-Test-New",
                        version = "GE-Test-New",
                        url = new Uri(Path.Combine(_root, "new.tar.gz")).AbsoluteUri,
                        sha512 = latestHash,
                        bytes = 0L,
                        installedAt = "2026-01-02T00:00:00+00:00",
                        path = Path.Combine(tools, "GE-Test-New"),
                    },
                },
            }));

        var catalog = Path.Combine(_root, "catalog.json");
        File.WriteAllText(
            catalog,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-test-new",
                        provider = "ge-test",
                        displayName = "GE-Test-New",
                        folder = "GE-Test-New",
                        channel = "stable",
                        version = "GE-Test-New",
                        url = new Uri(Path.Combine(_root, "new.tar.gz")).AbsoluteUri,
                        sha512 = latestHash,
                        bytes = 0L,
                    },
                    new
                    {
                        id = "ge-test-old",
                        provider = "ge-test",
                        displayName = "GE-Test-Old",
                        folder = "GE-Test-Old",
                        channel = "stable",
                        version = "GE-Test-Old",
                        url = new Uri(Path.Combine(_root, "old.tar.gz")).AbsoluteUri,
                        sha512 = new string('a', 128),
                        bytes = 0L,
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state, Path.Combine(_root, "cache"), catalog);

        var update = await host.RunAsync("--json", "proton", "update", "--all", "--yes");

        update.Succeeded.Should().BeTrue(update.StandardOutput + update.StandardError);
        Directory.Exists(Path.Combine(tools, "GE-Test-New")).Should().BeTrue();
        Directory.Exists(Path.Combine(tools, "GE-Test-Old")).Should().BeFalse();
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(state, "managed.json")));
        var managedIds = saved.RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("id").GetString())
            .ToArray();
        managedIds.Should().Equal("ge-test-new");
    }

    [Fact]
    public async Task SteamClosedGuardRefusesAMappingWhenTheClientIsRunning()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test"), "GE-Test");
        var fake = Path.Combine(_root, "fake-steam");
        File.Copy("/bin/sleep", fake);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.UserExecute);
        using var process = Process.Start(new ProcessStartInfo(fake, "60")
        {
            UseShellExecute = false,
        });
        try
        {
            process.Should().NotBeNull();
            var pid = Path.Combine(steam, "steam.pid");
            File.WriteAllText(pid, process!.Id.ToString());
            await using var host = await StartAsync(steam, tools);

            var run = await host.RunAsync(
                "--json", "proton", "use", "105600", "GE-Test", "--yes");

            run.Succeeded.Should().BeFalse();
            run.StandardOutput.Should().Contain("Steam is running");
        }
        finally
        {
            if (process is { HasExited: false })
                process.Kill();
        }
    }

    [Fact]
    public async Task CatalogRefreshVerifiesTheDocumentAndResetFallsBackToPinned()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var cache = Path.Combine(_root, "cache");
        var source = Path.Combine(_root, "runtime-catalog.json");
        var hash = new string('c', 128);
        File.WriteAllText(
            source,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-runtime",
                        displayName = "GE Runtime",
                        folder = "GE-Runtime",
                        channel = "stable",
                        version = "GE-Runtime",
                        url = new Uri(Path.Combine(_root, "runtime.tar.gz")).AbsoluteUri,
                        sha512 = hash,
                        bytes = 1L,
                        provider = "ge-test",
                    },
                },
            }));
        var catalogHash = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(source)))
            .ToLowerInvariant();
        await using var host = await StartAsync(steam, tools, cache: cache);

        var preview = await host.RunAsync(
            "--json", "proton", "catalog", "refresh", "--file", source,
            "--sha512", catalogHash);
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        Payload(preview.StandardOutput).GetProperty("preview").GetBoolean().Should().BeTrue();
        File.Exists(Path.Combine(cache, "catalog.json")).Should().BeFalse();

        var refresh = await host.RunAsync(
            "--json", "proton", "catalog", "refresh", "--file", source,
            "--sha512", catalogHash, "--yes");
        refresh.Succeeded.Should().BeTrue(refresh.StandardOutput + refresh.StandardError);
        File.Exists(Path.Combine(cache, "catalog.json")).Should().BeTrue();

        var runtime = await host.RunAsync("--json", "proton", "catalog");
        runtime.Succeeded.Should().BeTrue(runtime.StandardOutput + runtime.StandardError);
        var runtimePayload = Payload(runtime.StandardOutput);
        runtimePayload.GetProperty("entries").GetArrayLength().Should().Be(1);
        runtimePayload.GetProperty("entries")[0].GetProperty("id").GetString()
            .Should().Be("ge-runtime");
        runtimePayload.GetProperty("source").GetString()
            .Should().Contain("catalog.json");

        var reset = await host.RunAsync("--json", "proton", "catalog", "reset", "--yes");
        reset.Succeeded.Should().BeTrue(reset.StandardOutput + reset.StandardError);
        File.Exists(Path.Combine(cache, "catalog.json")).Should().BeFalse();
        var pinned = await host.RunAsync("--json", "proton", "catalog");
        pinned.Succeeded.Should().BeTrue(pinned.StandardOutput + pinned.StandardError);
        Payload(pinned.StandardOutput).GetProperty("source").GetString().Should().Be("pinned");
    }

    [Fact]
    public async Task CacheCleanDeletesDownloadsButKeepsTheCatalog()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        var archive = Path.Combine(cache, "archive.bin");
        var catalog = Path.Combine(cache, "catalog.json");
        File.WriteAllText(archive, "archive");
        File.WriteAllText(catalog, "{}");
        await using var host = await StartAsync(steam, tools, cache: cache);

        var preview = await host.RunAsync("--json", "proton", "cache", "clean");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        Payload(preview.StandardOutput).GetProperty("preview").GetBoolean().Should().BeTrue();
        File.Exists(archive).Should().BeTrue();

        var clean = await host.RunAsync("--json", "proton", "cache", "clean", "--yes");
        clean.Succeeded.Should().BeTrue(clean.StandardOutput + clean.StandardError);
        File.Exists(archive).Should().BeFalse();
        File.Exists(catalog).Should().BeTrue();
    }

    [Fact]
    public async Task CatalogFiltersByArchitectureAndSearch()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var catalog = Path.Combine(_root, "catalog.json");
        File.WriteAllText(
            catalog,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-x64",
                        displayName = "GE x64",
                        folder = "GE-x64",
                        channel = "stable",
                        version = "GE-x64",
                        url = new Uri(Path.Combine(_root, "x64.tar.gz")).AbsoluteUri,
                        sha512 = new string('d', 128),
                        bytes = 1L,
                        provider = "ge-test",
                        architecture = "x86_64",
                    },
                    new
                    {
                        id = "ge-arm",
                        displayName = "GE arm",
                        folder = "GE-arm",
                        channel = "stable",
                        version = "GE-arm",
                        url = new Uri(Path.Combine(_root, "arm.tar.gz")).AbsoluteUri,
                        sha512 = new string('e', 128),
                        bytes = 1L,
                        provider = "ge-test",
                        architecture = "aarch64",
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, catalog: catalog);

        var hostView = await host.RunAsync("--json", "proton", "catalog");
        hostView.Succeeded.Should().BeTrue(hostView.StandardOutput + hostView.StandardError);
        var hostEntries = Payload(hostView.StandardOutput).GetProperty("entries").EnumerateArray()
            .ToArray();
        hostEntries.Should().ContainSingle(entry =>
            entry.GetProperty("id").GetString() == "ge-x64");

        var arm = await host.RunAsync("--json", "proton", "catalog", "--arch", "aarch64");
        arm.Succeeded.Should().BeTrue(arm.StandardOutput + arm.StandardError);
        Payload(arm.StandardOutput).GetProperty("entries").EnumerateArray().Single()
            .GetProperty("id").GetString().Should().Be("ge-arm");

        var all = await host.RunAsync("--json", "proton", "catalog", "--all-arch");
        all.Succeeded.Should().BeTrue(all.StandardOutput + all.StandardError);
        Payload(all.StandardOutput).GetProperty("entries").GetArrayLength().Should().Be(2);

        var search = await host.RunAsync(
            "--json", "proton", "catalog", "--all-arch", "--search", "arm");
        search.Succeeded.Should().BeTrue(search.StandardOutput + search.StandardError);
        Payload(search.StandardOutput).GetProperty("entries").EnumerateArray().Single()
            .GetProperty("id").GetString().Should().Be("ge-arm");
    }

    [Fact]
    public async Task LaunchOptionSetAndUnsetPreserveUnrelatedTokens()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteLocalConfig(steam, "12345", 105600, "-old-option PROTON_LOG=1 DXVK_HUD=0");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        await using var host = await StartAsync(steam, tools);

        var preview = await host.RunAsync(
            "--json", "proton", "options", "105600", "--set", "DXVK_HUD=fps");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewItem = Payload(preview.StandardOutput).GetProperty("items")
            .EnumerateArray().Single();
        previewItem.GetProperty("after").GetString()
            .Should().Contain("DXVK_HUD=fps").And.Contain("PROTON_LOG=1")
            .And.Contain("-old-option").And.NotContain("DXVK_HUD=0");
        previewItem.GetProperty("commandPreview").GetString().Should().Contain("<game>");
        previewItem.GetProperty("tokens").EnumerateArray().Should().Contain(token =>
            token.GetProperty("kind").GetString() == "environment"
            && token.GetProperty("key").GetString() == "DXVK_HUD");
        File.ReadAllText(Path.Combine(
                steam, "userdata", "12345", "config", "localconfig.vdf"))
            .Should().Contain("DXVK_HUD=0");

        var write = await host.RunAsync(
            "--json", "proton", "options", "105600", "--set", "DXVK_HUD=fps", "--yes");
        write.Succeeded.Should().BeTrue(write.StandardOutput + write.StandardError);
        var afterSet = Payload(write.StandardOutput).GetProperty("items")
            .EnumerateArray().Single().GetProperty("after").GetString();
        afterSet.Should().Contain("DXVK_HUD=fps").And.Contain("PROTON_LOG=1");

        var unset = await host.RunAsync(
            "--json", "proton", "options", "105600", "--unset", "PROTON_LOG", "--yes");
        unset.Succeeded.Should().BeTrue(unset.StandardOutput + unset.StandardError);
        var afterUnset = Payload(unset.StandardOutput).GetProperty("items")
            .EnumerateArray().Single().GetProperty("after").GetString();
        afterUnset.Should().NotContain("PROTON_LOG").And.Contain("DXVK_HUD=fps")
            .And.Contain("-old-option");
    }

    [Fact]
    public void LaunchOptionSyntaxPreservesQuotedValuesAndWarnsAfterCommand()
    {
        var edited = ProtonLaunchOptionSyntax.Edit(
            "-old \"hello world\" PROTON_LOG=1",
            "DXVK_HUD=fps",
            "PROTON_LOG");

        edited.Should().Contain("\"hello world\"")
            .And.Contain("DXVK_HUD=fps")
            .And.NotContain("PROTON_LOG=1");

        var (tokens, warnings) = ProtonLaunchOptionSyntax.Analyze(
            "%command% PROTON_LOG=1");
        tokens.Should().Contain(token => token.Kind == "command");
        warnings.Should().ContainSingle(warning => warning.Contains("follows %command%"));
    }

    private async Task<ModuleTestHost> StartAsync(
        string steam,
        string tools,
        string? state = null,
        string? cache = null,
        string? catalog = null) =>
        await ModuleTestHost.StartAsync(new ProtonModule(), new ModuleTestHostOptions
        {
            Configuration = Configuration(steam, tools, state, cache, catalog),
            Settings = Settings,
        });

    private static readonly string[] Settings =
    [
        "RELIB_STEAM_ROOT", "RL_STEAM_ROOT", "RL_STEAM_HOME",
        "RL_PROTON_TOOLS", "RL_PROTON_STATE", "RL_PROTON_CACHE", "RL_PROTON_CATALOG",
        "RL_PROTON_CATALOG_CACHE",
    ];

    private Dictionary<string, string> Configuration(
        string steam,
        string tools,
        string? state,
        string? cache,
        string? catalog)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RELIB_STEAM_ROOT"] = steam,
            ["RL_STEAM_HOME"] = _root,
            ["RL_PROTON_TOOLS"] = tools,
            ["RL_PROTON_STATE"] = state ?? Path.Combine(_root, "state"),
            ["RL_PROTON_CACHE"] = cache ?? Path.Combine(_root, "cache"),
            ["RL_PROTON_CATALOG_CACHE"] = Path.Combine(
                cache ?? Path.Combine(_root, "cache"), "catalog.json"),
        };
        if (catalog is not null)
            values["RL_PROTON_CATALOG"] = catalog;
        return values;
    }

    private ModuleOptions Options(string steam) =>
        new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RELIB_STEAM_ROOT"] = steam,
                ["RL_PROTON_TOOLS"] = Path.Combine(steam, "compatibilitytools.d"),
                ["RL_PROTON_CACHE"] = Path.Combine(_root, "cache"),
                ["RL_PROTON_CATALOG_CACHE"] = Path.Combine(_root, "cache", "catalog.json"),
            }).WithSettings(Settings);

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
        var apps = Path.Combine(root, "steamapps");
        Directory.CreateDirectory(Path.Combine(apps, "common", installDirectory));
        File.WriteAllText(Path.Combine(root, "steam.sh"), "#!/bin/sh\n");
        File.WriteAllText(
            Path.Combine(apps, $"appmanifest_{appId}.acf"),
            $$"""
            "AppState"
            {
                "appid" "{{appId}}"
                "name" "{{name}}"
                "StateFlags" "4"
                "installdir" "{{installDirectory}}"
            }
            """);
    }

    private static void WriteTool(string root, string version)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "proton"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(root, "version"), version + "\n");
        File.WriteAllText(
            Path.Combine(root, "compatibilitytool.vdf"),
            "\"compatibilitytools\" { \"compatibilitytools\" { } }\n");
    }

    private static void WriteLocalConfig(
        string root,
        string userId,
        uint appId,
        string options)
    {
        var config = Path.Combine(root, "userdata", userId, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "localconfig.vdf"),
            $$"""
            "UserLocalConfigStore"
            {
                "Software" { "Valve" { "Steam" { "apps" { "{{appId}}" { "LaunchOptions" "{{options}}" } } } } }
            }
            """);
    }

    private static void WriteConfig(string root)
    {
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "config.vdf"),
            """
            "InstallConfigStore"
            {
                "Software" { "Valve" { "Steam" { "CompatToolMapping" { } } } }
            }
            """);
    }

    private static void WriteArchive(
        string path,
        string folder = "GE-Test",
        string version = "GE-Test")
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        WriteEntry(tar, $"{folder}/proton", "#!/bin/sh\nexit 0\n");
        WriteEntry(tar, $"{folder}/version", version + "\n");
        WriteEntry(
            tar,
            $"{folder}/compatibilitytool.vdf",
            "\"compatibilitytools\" { \"compatibilitytools\" { } }\n");
    }

    private static void WriteEntry(TarWriter tar, string name, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
        });
    }
    private sealed class StubRecipeAuthority : ILibraryRecipeAuthority
    {
        public Task<IReadOnlyList<LocalGame>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LocalGame>>([]);

        public Task<LocalGame?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);

        public Task<LibraryAddResult> AddAsync(
            LocalGame game,
            CancellationToken ct = default) =>
            Task.FromResult(LibraryAddResult.Refused(
                LocalGameErrors.Invalid, "The conformance host does not store recipes."));

        public Task<LocalGame?> UpdateMetadataAsync(
            string id,
            LibraryMetadataPatch patch,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);

        public Task<LocalGame?> UpdateArtworkAsync(
            string id,
            LibraryArtworkPatch artwork,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);

        public Task<LocalGame?> UpdateProfileOverridesAsync(
            string id,
            string profileId,
            Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> update,
            CancellationToken ct = default) =>
            Task.FromResult<LocalGame?>(null);
    }

}
