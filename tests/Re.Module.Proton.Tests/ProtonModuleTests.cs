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

    public ProtonModuleTests() => Directory.CreateDirectory(_root);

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
        catalog.Entries.Should().NotBeEmpty();
        catalog.Entries.Select(entry => entry.Id).Should().OnlyHaveUniqueItems();
        catalog.Entries.Select(entry => entry.Provider).Distinct().Should().Contain(
            ["proton-ge", "proton-cachyos", "dw-proton", "proton-wineland",
                "proton-em", "proton-rtsp", "luxtorpeda"]);
        catalog.Entries.Should().OnlyContain(entry =>
            (entry.Channel == "stable" || entry.Channel == "preview")
            && entry.Bytes > 0
            && entry.Sha512.Length == 128
            && entry.Sha512.All(Uri.IsHexDigit)
            && Uri.IsWellFormedUriString(entry.Url, UriKind.Absolute)
            && ProtonReleaseTag.Normalize(entry.ReleaseTag) != null);
        catalog.LatestFor("proton-cachyos", "preview")!.Channel.Should().Be("preview");

        var ge = catalog.Entries.Where(entry => entry.Provider == "proton-ge").ToArray();
        ge.Should().NotBeEmpty();
        ge.Should().OnlyContain(entry => entry.Channel == "stable" && entry.Version == entry.Folder);
        var newest = ge[0];
        catalog.LatestFor("proton-ge", "stable", newest.Architecture)!.Id
            .Should().Be(newest.Id, "catalog order is the tested newest-first source of truth");
        var current = new ProtonManagedTool(
            newest.Id, newest.Folder, newest.Version, newest.Url, newest.Sha512,
            newest.Bytes, DateTimeOffset.UnixEpoch, Path.Combine(_root, newest.Folder));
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
        var entries = Payload(catalog.StandardOutput).GetProperty("entries")
            .EnumerateArray().ToArray();
        entries.Should().NotBeEmpty();
        entries.Should().Contain(entry =>
            entry.GetProperty("provider").GetString() == "proton-ge"
            && entry.GetProperty("channel").GetString() == "stable");

        var preview = await host.RunAsync(
            "--json", "proton", "catalog", "--provider", "proton-cachyos", "--channel", "preview");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewEntries = Payload(preview.StandardOutput).GetProperty("entries")
            .EnumerateArray().ToArray();
        previewEntries.Should().NotBeEmpty();
        previewEntries.Should().OnlyContain(entry =>
            entry.GetProperty("provider").GetString() == "proton-cachyos"
            && entry.GetProperty("channel").GetString() == "preview");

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
        var expected = new ProtonCatalog(Options(steam))
            .LatestFor("proton-ge", "stable", ProtonArchitectures.X86_64)!;
        detail.Should().Contain(expected.Version).And.Contain("proton-ge")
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

            var provider = SurfaceOf(host);
            var row = (await provider.ReadAsync(CancellationToken.None))
                .Sections.Single(section => section.Id == "proton.games.steam").Items
                .Should().ContainSingle().Which;
            row.Form.Should().NotBeNull();
            var form = row.Form!;
            Func<Task> submit = () => ((ISurfaceFormProvider)provider).SubmitAsync(
                new SurfaceFormRequest(
                    "proton.tools",
                    row.Id,
                    form.Revision!,
                    new Dictionary<string, string> { ["tool"] = "GE-Test" }),
                CancellationToken.None);
            var refusal = await submit.Should().ThrowAsync<SurfaceEditException>();
            refusal.Which.Code.Should().Be("surface.form-rejected");
            refusal.Which.Message.Should().Contain("Steam is running");
            File.ReadAllText(Path.Combine(steam, "config", "config.vdf"))
                .Should().NotContain("GE-Test");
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

    [Fact]
    public async Task RegisteredSurfaceShowsRealToolsManagedBuildsCatalogSummaryAndMounts()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Proton11-16"), "GE-Proton11-16");
        WriteTool(Path.Combine(tools, "Custom-Tool"), "Custom-Tool");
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
                        provider = "proton-ge",
                        channel = "stable",
                        folder = "GE-Proton11-16",
                        version = "GE-Proton11-16",
                        url = "file:///unused",
                        sha512 = new string('0', 128),
                        bytes = 0L,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(tools, "GE-Proton11-16"),
                        architecture = "x86_64",
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state);

        var provider = SurfaceOf(host);
        var surface = await provider.ReadAsync(CancellationToken.None);

        surface.Id.Should().Be(ProtonSurfaceProvider.SurfaceId);
        surface.Id.Should().Be("proton.tools");
        surface.Title.Should().Be("Proton");
        surface.Version.Should().Be(1);
        surface.Catalog.Should().BeNull();
        surface.Sections.Select(section => section.Id).Should()
            .Equal("proton.tools", "proton.managed", "proton.games.steam",
                "proton.catalog", "proton.offers");

        surface.Mounts.Should().NotBeNull();
        var mounts = surface.Mounts!;
        mounts.Select(mount => mount.Id).Should().OnlyHaveUniqueItems();
        var sidebar = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.Sidebar).Which;
        sidebar.Title.Should().Be("Proton");
        sidebar.SectionId.Should().BeNull();
        sidebar.HiddenByDefault.Should().BeFalse();
        sidebar.Glyph.Should().NotBeNull();
        sidebar.Glyph!.Name.Should().Be("Layers");
        sidebar.Glyph.Outline.Should().NotBeNullOrEmpty();
        sidebar.Glyph.Lift.Should().NotBe(0);
        var appbar = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.AppBar).Which;
        appbar.Title.Should().Be("Proton");
        appbar.HiddenByDefault.Should().BeTrue();
        appbar.Glyph.Should().NotBeNull();
        appbar.Glyph!.Detail.Should().Be(sidebar.Glyph.Detail);
        var tab = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.GameTab).Which;
        tab.Title.Should().Be("Proton");
        tab.SectionId.Should().Be("proton.games.steam");
        tab.Glyph.Should().NotBeNull();
        var menu = mounts.Should()
            .ContainSingle(mount => mount.Slot == SurfaceSlots.GameMenu).Which;
        menu.Title.Should().Be("Proton");
        menu.SectionId.Should().Be("proton.games.steam");
        mounts.Should().HaveCount(4);

        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        toolItems.Should().Contain(item =>
            item.Title == "GE-Proton11-16"
            && item.Subtitle!.Contains("managed", StringComparison.Ordinal)
            && item.Subtitle.Contains("update available", StringComparison.Ordinal));
        toolItems.Should().Contain(item =>
            item.Title == "Custom-Tool"
            && item.Subtitle!.Contains("custom", StringComparison.Ordinal)
            && item.Subtitle.Contains(ProtonArchitectures.Host, StringComparison.Ordinal));
        toolItems.Should().OnlyContain(item =>
            item.GameId == null
            && item.Package != null
            && item.Package.Installed
            && item.Package.Target == "Steam"
            && item.Package.Bytes == 0
            && item.Package.Revision.Length == 128
            && item.Package.Revision.All(char.IsAsciiHexDigitLower));
        toolItems.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        var managedToolItem = toolItems.Should()
            .ContainSingle(item => item.Title == "GE-Proton11-16").Which;
        managedToolItem.Package!.CanRemove.Should().BeTrue();
        managedToolItem.Package.Provider.Should().Be("proton-ge");
        managedToolItem.Package.Version.Should().Be("GE-Proton11-16");
        toolItems.Should().ContainSingle(item => item.Title == "Custom-Tool")
            .Which.Package!.CanRemove.Should().BeFalse(
                "an external compatibility tool is not owned by Rook");

        var managedItems = surface.Sections.Single(section => section.Id == "proton.managed").Items;
        managedItems.Should().ContainSingle();
        managedItems[0].Title.Should().Be("GE-Proton11-16");
        managedItems[0].Subtitle.Should().Contain("x86_64")
            .And.Contain("update available");
        managedItems[0].Package.Should().NotBeNull();
        managedItems[0].Package!.Installed.Should().BeTrue();
        managedItems[0].Package!.Target.Should().Be("Steam");

        var gameItems = surface.Sections
            .Single(section => section.Id == "proton.games.steam").Items;
        gameItems.Should().ContainSingle();
        gameItems[0].Title.Should().Be("Terraria");
        gameItems[0].Subtitle.Should().Be("Default");
        gameItems[0].GameId.Should().Be("steam:105600");
        gameItems[0].RelatedItemId.Should().BeNull();
        gameItems[0].Package.Should().BeNull();
        gameItems[0].Form.Should().NotBeNull();
        var gameForm = gameItems[0].Form!;
        var toolField = gameForm.Fields.Should().ContainSingle().Which;
        toolField.Name.Should().Be("tool");
        toolField.Type.Should().Be("enum");
        toolField.Default.Should().Be("Default");
        toolField.Choices!.Should().Contain("Default").And.Contain("GE-Proton11-16")
            .And.Contain("Custom-Tool");
        gameForm.Submit.Should().Be("Apply mapping");
        gameForm.Revision.Should().MatchRegex("^[0-9a-f]{128}$");
        gameForm.Effects.Should().Equal("write");

        var catalogItems = surface.Sections.Single(section => section.Id == "proton.catalog").Items;
        catalogItems.Should().Contain(item =>
            item.Id == "proton.catalog-offers"
            && item.Subtitle!.Contains("offers from ", StringComparison.Ordinal));
        catalogItems.Should().Contain(item =>
            item.Id == "proton.catalog-compatible"
            && item.Subtitle!.Contains(ProtonArchitectures.Host, StringComparison.Ordinal));
        catalogItems.Should().Contain(item => item.Id == "proton.catalog-channels");

        var offerItems = surface.Sections.Single(section => section.Id == "proton.offers").Items;
        offerItems.Should().NotBeEmpty();
        offerItems.Should().OnlyContain(item => item.Package != null);
        offerItems.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        offerItems.Select(item => item.Package!.Revision).Should().OnlyContain(
            revision => revision.Length == 128 && revision.All(char.IsAsciiHexDigitLower));
        var offer = offerItems.Should()
            .ContainSingle(item => item.Id == "proton.offer.ge-proton-11-16").Which;
        offer.Title.Should().Be("GE-Proton 11-16");
        offer.Subtitle.Should().Contain("proton-ge")
            .And.Contain("stable")
            .And.Contain(ProtonArchitectures.Host)
            .And.NotContain("installed");
        offer.Package!.Version.Should().Be("GE-Proton11-16");
        offer.Package.Provider.Should().Be("proton-ge");
        offer.Package.Channel.Should().Be("stable");
        offer.Package.Architecture.Should().Be("x86_64");
        offer.Package.Bytes.Should().BeGreaterThan(0);
        offer.Package.Compatible.Should().BeTrue();
        offer.Package.Installed.Should().BeFalse(
            "the managed record pins a different archive than the catalog offer");
        offer.Package.Target.Should().Be("Steam");
        offer.Package.ReleaseTag.Should().Be("GE-Proton11-16");
        offer.Package.CanRemove.Should().BeFalse();
        var updateOffer = offerItems.Should()
            .ContainSingle(item => item.Package!.UpdateFrom == "GE-Proton11-16").Which;
        updateOffer.Package!.Installed.Should().BeFalse();
        updateOffer.Package.Bytes.Should().BeGreaterThan(0);

        var visibleText = string.Join(
            " ",
            surface.Sections.SelectMany(section => section.Items).SelectMany(item => new[]
            {
                item.Id,
                item.Title,
                item.Subtitle ?? string.Empty,
                item.Package?.Version ?? string.Empty,
                item.Package?.Provider ?? string.Empty,
                item.Package?.Channel ?? string.Empty,
                item.Package?.Architecture ?? string.Empty,
                item.Package?.Target ?? string.Empty,
                item.Package?.ReleaseTag ?? string.Empty,
                item.Package?.UpdateFrom ?? string.Empty,
                item.Package?.Revision ?? string.Empty,
            }));
        visibleText.Should().NotContain(_root)
            .And.NotContain(steam)
            .And.NotContain(tools);

        var edit = () => provider.EditAsync(
            new SurfaceEdit("proton.tools", SurfaceEditKinds.SetFavorite)
            {
                ItemId = "proton.tool.ge-proton11-16",
                Value = true,
            },
            CancellationToken.None);
        await edit.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public void SurfaceReportsClearEmptyStatesWithoutSteamToolsOrCatalogOffers()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var emptyCatalog = Path.Combine(_root, "empty-catalog.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(emptyCatalog, """{"schemaVersion":1,"entries":[]}""");
        var options = new ModuleOptions(false, null, Configuration(steam, tools, null, null, emptyCatalog))
            .WithSettings(Settings);
        // A developer machine may have compatibility tools under /usr/share even with an empty Steam root.
        var surface = ProtonSurfaceProvider.Project([], steamFound: false, new ProtonCatalog(options));

        surface.Id.Should().Be("proton.tools");
        surface.Mounts.Should().NotBeNull();
        surface.Mounts!.Should().Contain(mount => mount.Slot == SurfaceSlots.Sidebar);

        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        toolItems.Should().ContainSingle();
        toolItems[0].Id.Should().Be("proton.no-tools");
        toolItems[0].Title.Should().Be("No compatibility tools found");
        toolItems[0].Subtitle.Should().Contain("Steam was not found");

        var managedItems = surface.Sections.Single(section => section.Id == "proton.managed").Items;
        managedItems.Should().ContainSingle();
        managedItems[0].Id.Should().Be("proton.no-managed-builds");
        managedItems[0].Subtitle.Should().Contain("No Proton builds installed by Rook");

        var catalogItems = surface.Sections.Single(section => section.Id == "proton.catalog").Items;
        catalogItems.Should().ContainSingle();
        catalogItems[0].Id.Should().Be("proton.no-catalog-offers");
        catalogItems[0].Title.Should().Be("No catalog offers");

        var offerItems = surface.Sections.Single(section => section.Id == "proton.offers").Items;
        offerItems.Should().ContainSingle();
        offerItems[0].Id.Should().Be("proton.no-offers");
        offerItems[0].Title.Should().Be("No available builds");

        var visibleText = string.Join(
            " ",
            surface.Sections.SelectMany(section => section.Items).SelectMany(item => new[]
            {
                item.Id,
                item.Title,
                item.Subtitle ?? string.Empty,
            }));
        visibleText.Should().NotContain(emptyCatalog).And.NotContain(_root);
    }

    [Fact]
    public async Task SurfaceStaysReadableWhenTheConfiguredCatalogIsBroken()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var brokenCatalog = Path.Combine(_root, "broken-catalog.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(brokenCatalog, "{not-json");
        await using var host = await StartAsync(steam, tools, catalog: brokenCatalog);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);

        surface.Sections.Select(section => section.Id).Should()
            .Equal("proton.tools", "proton.managed", "proton.catalog", "proton.offers");
        var catalogItems = surface.Sections.Single(section => section.Id == "proton.catalog").Items;
        catalogItems.Should().ContainSingle();
        catalogItems[0].Id.Should().Be("proton.catalog-unavailable");
        catalogItems[0].Subtitle.Should().Be("The Proton catalog could not be read.");
        var offerItems = surface.Sections.Single(section => section.Id == "proton.offers").Items;
        offerItems.Should().ContainSingle();
        offerItems[0].Id.Should().Be("proton.offers-unavailable");
        offerItems[0].Title.Should().Be("Offers unavailable");
        offerItems[0].Subtitle.Should().Be("The Proton catalog could not be read.");

        var visibleText = string.Join(
            " ",
            surface.Sections.SelectMany(section => section.Items).SelectMany(item => new[]
            {
                item.Id,
                item.Title,
                item.Subtitle ?? string.Empty,
            }));
        visibleText.Should().NotContain(brokenCatalog).And.NotContain("{not-json");
    }

    [Fact]
    public async Task OffersMarkExactInstalledBuildsAndRevisionTracksScope()
    {
        var steam = Path.Combine(_root, "steam");
        var toolsA = Path.Combine(_root, "tools-a");
        var toolsB = Path.Combine(_root, "tools-b");
        var archive = Path.Combine(_root, "GE-Exact.tar.gz");
        WriteArchive(archive, "GE-Exact", "GE-Exact");
        var hash = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(archive)))
            .ToLowerInvariant();
        var url = new Uri(archive).AbsoluteUri;
        var size = new FileInfo(archive).Length;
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
                        id = "ge-exact",
                        displayName = "GE Exact",
                        folder = "GE-Exact",
                        channel = "stable",
                        version = "GE-Exact",
                        url,
                        sha512 = hash,
                        bytes = size,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                    new
                    {
                        id = "ge-mismatch",
                        displayName = "GE Mismatch",
                        folder = "GE-Mismatch",
                        channel = "stable",
                        version = "GE-Mismatch",
                        url,
                        sha512 = hash,
                        bytes = size,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        WriteTool(Path.Combine(toolsA, "GE-Exact"), "GE-Exact");
        WriteTool(Path.Combine(toolsA, "GE-Mismatch"), "GE-Mismatch");
        var stateA = Path.Combine(_root, "state-a");
        Directory.CreateDirectory(stateA);
        File.WriteAllText(
            Path.Combine(stateA, "managed.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                tools = new[]
                {
                    new
                    {
                        id = "ge-exact",
                        folder = "GE-Exact",
                        version = "GE-Exact",
                        url,
                        sha512 = hash,
                        bytes = size,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(toolsA, "GE-Exact"),
                        provider = "ge-test",
                        channel = "stable",
                        architecture = ProtonArchitectures.Host,
                    },
                    new
                    {
                        id = "ge-mismatch",
                        folder = "GE-Mismatch",
                        version = "GE-Mismatch",
                        url,
                        sha512 = new string('f', 128),
                        bytes = size,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path = Path.Combine(toolsA, "GE-Mismatch"),
                        provider = "ge-test",
                        channel = "stable",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));

        string exactRevision;
        await using (var hostA = await StartAsync(
            steam, toolsA, stateA, Path.Combine(_root, "cache-a"), catalog))
        {
            var surface = await SurfaceOf(hostA).ReadAsync(CancellationToken.None);
            var offers = surface.Sections.Single(section => section.Id == "proton.offers").Items;
            offers.Should().HaveCount(2);
            var exact = offers.Should()
                .ContainSingle(item => item.Id == "proton.offer.ge-exact").Which;
            exact.Package.Should().NotBeNull();
            exact.Package!.Installed.Should().BeTrue();
            exact.Package.Compatible.Should().BeTrue();
            exact.Package.Revision.Should().MatchRegex("^[0-9a-f]{128}$");
            exactRevision = exact.Package.Revision;
            var mismatch = offers.Should()
                .ContainSingle(item => item.Id == "proton.offer.ge-mismatch").Which;
            mismatch.Package.Should().NotBeNull();
            mismatch.Package!.Installed.Should().BeFalse(
                "the recorded archive hash differs from the pinned offer");
        }

        await using (var hostB = await StartAsync(
            steam, toolsB, Path.Combine(_root, "state-b"),
            Path.Combine(_root, "cache-b"), catalog))
        {
            var surface = await SurfaceOf(hostB).ReadAsync(CancellationToken.None);
            var offer = surface.Sections.Single(section => section.Id == "proton.offers").Items
                .Should().ContainSingle(item => item.Id == "proton.offer.ge-exact").Which;
            offer.Package.Should().NotBeNull();
            offer.Package!.Installed.Should().BeFalse();
            offer.Package.Revision.Should().MatchRegex("^[0-9a-f]{128}$");
            offer.Package.Revision.Should().NotBe(exactRevision,
                "the destination scope is part of the stable offer identity");
        }
    }

    [Fact]
    public async Task PackageInstallerInstallsPinnedLocalArchiveWithNamedStages()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var state = Path.Combine(_root, "state");
        var cache = Path.Combine(_root, "cache");
        var archive = Path.Combine(_root, "GE-Surface.tar.gz");
        WriteArchive(archive, "GE-Surface", "GE-Surface");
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
                        id = "ge-surface",
                        displayName = "GE Surface",
                        folder = "GE-Surface",
                        channel = "stable",
                        version = "GE-Surface",
                        url = new Uri(archive).AbsoluteUri,
                        sha512 = hash,
                        bytes = new FileInfo(archive).Length,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state, cache, catalog);

        var provider = SurfaceOf(host);
        provider.Should().BeAssignableTo<ISurfacePackageInstaller>();
        var installer = (ISurfacePackageInstaller)provider;
        var surface = await provider.ReadAsync(CancellationToken.None);
        var offer = surface.Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        offer.Id.Should().Be("proton.offer.ge-surface");
        offer.Title.Should().Be("GE Surface");
        offer.Package.Should().NotBeNull();
        var package = offer.Package!;
        package.Version.Should().Be("GE-Surface");
        package.Provider.Should().Be("ge-test");
        package.Channel.Should().Be("stable");
        package.Architecture.Should().Be(ProtonArchitectures.Host);
        package.Bytes.Should().Be(new FileInfo(archive).Length);
        package.Compatible.Should().BeTrue();
        package.Installed.Should().BeFalse();

        var stages = new List<string>();
        await installer.InstallAsync(offer.Id, package.Revision, stages.Add, CancellationToken.None);

        File.Exists(Path.Combine(tools, "GE-Surface", "proton")).Should().BeTrue();
        File.ReadAllText(Path.Combine(tools, "GE-Surface", "version"))
            .Trim().Should().Be("GE-Surface");
        File.ReadAllText(Path.Combine(state, "managed.json")).Should().Contain("ge-surface");
        stages.Should().ContainInOrder(
            "Validating offer",
            "Validating destination",
            "Downloading and verifying archive",
            "Extracting archive",
            "Installing build",
            "Recording managed build",
            "Completed");
        stages.Should().OnlyContain(
            stage => !stage.Contains(_root, StringComparison.Ordinal));

        var updated = await provider.ReadAsync(CancellationToken.None);
        var installed = updated.Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        installed.Package.Should().NotBeNull();
        installed.Package!.Installed.Should().BeTrue();
        installed.Package.Revision.Should().Be(package.Revision);

        var marker = Path.Combine(tools, "GE-Surface", "marker.txt");
        File.WriteAllText(marker, "keep");
        var retryStages = new List<string>();
        Func<Task> again = () => installer.InstallAsync(
            offer.Id, package.Revision, retryStages.Add, CancellationToken.None);
        var installedRefusal = await again.Should().ThrowAsync<SurfaceEditException>();
        installedRefusal.Which.Code.Should().Be("surface.install-installed");
        installedRefusal.Which.Message.Should().Contain("already installed");
        File.Exists(marker).Should().BeTrue();
        retryStages.Should().NotContain("Extracting archive");
        using (var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(state, "managed.json"))))
        {
            document.RootElement.GetProperty("tools").GetArrayLength().Should().Be(1);
        }
    }

    [Fact]
    public async Task PackageInstallerRejectsStaleRevisionAfterCatalogReload()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var state = Path.Combine(_root, "state");
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        var archive = Path.Combine(_root, "GE-Shift.tar.gz");
        WriteArchive(archive, "GE-Shift", "GE-Shift");
        var hash = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(archive)))
            .ToLowerInvariant();
        var size = new FileInfo(archive).Length;
        var url = new Uri(archive).AbsoluteUri;
        File.WriteAllText(
            Path.Combine(cache, "catalog.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-shift",
                        displayName = "GE Shift",
                        folder = "GE-Shift",
                        channel = "stable",
                        version = "GE-Shift",
                        url,
                        sha512 = hash,
                        bytes = size,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state, cache);

        var provider = SurfaceOf(host);
        var first = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        first.Package.Should().NotBeNull();
        var staleRevision = first.Package!.Revision;

        var changed = Path.Combine(_root, "shift-catalog-v2.json");
        File.WriteAllText(
            changed,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-shift",
                        displayName = "GE Shift 2",
                        folder = "GE-Shift",
                        channel = "stable",
                        version = "GE-Shift-2",
                        url,
                        sha512 = hash,
                        bytes = size,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        var changedHash = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(changed)))
            .ToLowerInvariant();
        var refresh = await host.RunAsync(
            "--json", "proton", "catalog", "refresh",
            "--file", changed, "--sha512", changedHash, "--yes");
        refresh.Succeeded.Should().BeTrue(refresh.StandardOutput + refresh.StandardError);

        var current = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        current.Package.Should().NotBeNull();
        current.Package!.Version.Should().Be("GE-Shift-2");
        current.Package.Revision.Should().NotBe(staleRevision);

        var installer = (ISurfacePackageInstaller)provider;
        var stages = new List<string>();
        Func<Task> install = () => installer.InstallAsync(
            first.Id, staleRevision, stages.Add, CancellationToken.None);
        var staleRefusal = await install.Should().ThrowAsync<SurfaceEditException>();
        staleRefusal.Which.Code.Should().Be("surface.install-stale");
        staleRefusal.Which.Message.Should().Contain("changed since it was read");
        Directory.Exists(Path.Combine(tools, "GE-Shift")).Should().BeFalse();
        stages.Should().NotContain("Downloading and verifying archive");
    }

    [Fact]
    public async Task PackageInstallerRejectsIncompatibleAndUnknownOffers()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var catalog = Path.Combine(_root, "catalog.json");
        var otherArchitecture = ProtonArchitectures.Host == ProtonArchitectures.X86_64
            ? ProtonArchitectures.Aarch64
            : ProtonArchitectures.X86_64;
        File.WriteAllText(
            catalog,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "ge-other-arch",
                        displayName = "GE Other Arch",
                        folder = "GE-OtherArch",
                        channel = "stable",
                        version = "GE-OtherArch",
                        url = new Uri(Path.Combine(_root, "unused.tar.gz")).AbsoluteUri,
                        sha512 = new string('a', 128),
                        bytes = 1L,
                        provider = "ge-test",
                        architecture = otherArchitecture,
                    },
                },
            }));
        await using var host = await StartAsync(
            steam, tools, Path.Combine(_root, "state"),
            Path.Combine(_root, "cache"), catalog);

        var provider = SurfaceOf(host);
        var offer = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        offer.Package.Should().NotBeNull();
        offer.Package!.Compatible.Should().BeFalse();
        offer.Package.Installed.Should().BeFalse();
        var installer = (ISurfacePackageInstaller)provider;
        var stages = new List<string>();

        Func<Task> incompatible = () => installer.InstallAsync(
            offer.Id, offer.Package.Revision, stages.Add, CancellationToken.None);
        var incompatibleRefusal = await incompatible.Should()
            .ThrowAsync<SurfaceEditException>();
        incompatibleRefusal.Which.Code.Should().Be("surface.install-incompatible");
        incompatibleRefusal.Which.Message.Should().Contain("this host");

        Func<Task> unknown = () => installer.InstallAsync(
            "proton.offer.missing", offer.Package.Revision, stages.Add, CancellationToken.None);
        var unknownRefusal = await unknown.Should().ThrowAsync<SurfaceEditException>();
        unknownRefusal.Which.Code.Should().Be("surface.item-not-found");

        Func<Task> traversal = () => installer.InstallAsync(
            "proton.offer.../../escape", offer.Package.Revision,
            stages.Add, CancellationToken.None);
        var traversalRefusal = await traversal.Should().ThrowAsync<SurfaceEditException>();
        traversalRefusal.Which.Code.Should().Be("surface.item-not-found");

        Func<Task> malformed = () => installer.InstallAsync(
            offer.Id, offer.Package.Revision.ToUpperInvariant(),
            stages.Add, CancellationToken.None);
        var malformedRefusal = await malformed.Should().ThrowAsync<SurfaceEditException>();
        malformedRefusal.Which.Code.Should().Be("surface.install-stale");
        malformedRefusal.Which.Message.Should().Contain("lowercase SHA-512");

        Directory.Exists(Path.Combine(tools, "GE-OtherArch")).Should().BeFalse();
        Directory.Exists(Path.Combine(_root, "escape")).Should().BeFalse();
        stages.Should().NotContain("Downloading and verifying archive");
    }

    [Fact]
    public async Task PackageInstallerNeverReplacesAnExistingDestinationFolder()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var existing = Path.Combine(tools, "GE-Existing");
        Directory.CreateDirectory(existing);
        var marker = Path.Combine(existing, "marker.txt");
        File.WriteAllText(marker, "keep");
        var archive = Path.Combine(_root, "GE-Existing.tar.gz");
        WriteArchive(archive, "GE-Existing", "GE-Existing");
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
                        id = "ge-existing",
                        displayName = "GE Existing",
                        folder = "GE-Existing",
                        channel = "stable",
                        version = "GE-Existing",
                        url = new Uri(archive).AbsoluteUri,
                        sha512 = hash,
                        bytes = new FileInfo(archive).Length,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(
            steam, tools, Path.Combine(_root, "state"),
            Path.Combine(_root, "cache"), catalog);

        var provider = SurfaceOf(host);
        var offer = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        offer.Package.Should().NotBeNull();
        offer.Package!.Installed.Should().BeFalse(
            "an unmanaged folder is not this exact managed build");
        var installer = (ISurfacePackageInstaller)provider;
        var stages = new List<string>();
        Func<Task> install = () => installer.InstallAsync(
            offer.Id, offer.Package.Revision, stages.Add, CancellationToken.None);
        var refusal = await install.Should().ThrowAsync<SurfaceEditException>();
        refusal.Which.Code.Should().Be("surface.install-rejected");
        refusal.Which.Message.Should().Contain("already exists");
        File.ReadAllText(marker).Should().Be("keep");
        File.Exists(Path.Combine(existing, "proton")).Should().BeFalse();
        stages.Should().NotContain("Extracting archive");
    }

    [Fact]
    public async Task DiscoveryUsesManifestIdentityVersionTokensAndDirectManifests()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteCompatMapping(steam, 105600, "dwproton_custom");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteToolWithManifest(
            Path.Combine(tools, "Folder-Differs"),
            "1794582524 dwproton-11.0-17",
            "dwproton_custom",
            "DW Custom");
        var direct = Path.Combine(tools, "Extra-Tool");
        Directory.CreateDirectory(direct);
        File.WriteAllText(Path.Combine(direct, "proton"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(direct, "version"), "Extra-1\n");
        File.WriteAllText(
            Path.Combine(tools, "extra.vdf"),
            """
            "compatibilitytools"
            {
                "compat_tools"
                {
                    "extra_manifest"
                    {
                        "install_path" "Extra-Tool"
                        "display_name" "Extra Tool"
                        "from_oslist" "windows"
                        "to_oslist" "linux"
                    }
                }
            }
            """);
        await using var host = await StartAsync(steam, tools);

        var list = await host.RunAsync("--json", "proton", "list");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var listed = Payload(list.StandardOutput).GetProperty("tools").EnumerateArray()
            .ToArray();
        var folderTool = listed.Should()
            .ContainSingle(tool => tool.GetProperty("folder").GetString() == "Folder-Differs").Which;
        folderTool.GetProperty("mappingName").GetString().Should().Be("dwproton_custom");
        folderTool.GetProperty("displayName").GetString().Should().Be("DW Custom");
        folderTool.GetProperty("version").GetString().Should().Be("dwproton-11.0-17");
        var directTool = listed.Should()
            .ContainSingle(tool => tool.GetProperty("folder").GetString() == "Extra-Tool").Which;
        directTool.GetProperty("mappingName").GetString().Should().Be("extra_manifest");
        directTool.GetProperty("displayName").GetString().Should().Be("Extra Tool");
        directTool.GetProperty("version").GetString().Should().Be("Extra-1");

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        var custom = toolItems.Should().ContainSingle(item => item.Title == "DW Custom").Which;
        custom.Subtitle.Should().Contain("local custom tool")
            .And.Contain("dwproton-11.0-17")
            .And.Contain(ProtonArchitectures.Host)
            .And.NotContain("1794582524");
        custom.Package.Should().NotBeNull();
        custom.Package!.Installed.Should().BeTrue();
        custom.Package.Target.Should().Be("Steam");
        custom.Package.CanRemove.Should().BeFalse();
        custom.Package.Bytes.Should().Be(0);
        custom.Package.Revision.Should().MatchRegex("^[0-9a-f]{128}$");
        toolItems.Should().ContainSingle(item => item.Title == "Extra Tool")
            .Which.Package!.Provider.Should().Be("custom");

        var games = surface.Sections.Single(section => section.Id == "proton.games.steam").Items;
        var game = games.Should().ContainSingle().Which;
        game.Title.Should().Be("Terraria");
        game.Subtitle.Should().Be("DW Custom");
        game.GameId.Should().Be("steam:105600");
        game.RelatedItemId.Should().Be(custom.Id);
    }

    [Fact]
    public async Task SteamCommonToolsWithoutManifestsAndNativeCustomToolsAppearWithPackages()
    {
        var steam = Path.Combine(_root, "steam");
        var proton = Path.Combine(steam, "steamapps", "common", "Proton 9.0");
        Directory.CreateDirectory(proton);
        File.WriteAllText(Path.Combine(proton, "proton"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(proton, "version"), "proton-9.0-20260101\n");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var native = Path.Combine(tools, "Native-Tool");
        Directory.CreateDirectory(native);
        File.WriteAllText(
            Path.Combine(native, "compatibilitytool.vdf"),
            """
            "compatibilitytools"
            {
                "compat_tools"
                {
                    "native_tool"
                    {
                        "install_path" "."
                        "display_name" "Native Tool"
                    }
                }
            }
            """);
        File.WriteAllText(
            Path.Combine(native, "toolmanifest.vdf"),
            """
            "manifest" { "version" "2" "commandline" "/run.sh %verb%" }
            """);
        File.WriteAllText(Path.Combine(native, "version"), "Native-1\n");
        await using var host = await StartAsync(steam, tools);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        var official = toolItems.Should()
            .ContainSingle(item => item.Title == "Proton 9.0").Which;
        official.Subtitle.Should().Contain("Steam built-in")
            .And.Contain("proton-9.0-20260101");
        official.Package!.Provider.Should().Be("valve");
        official.Package.Channel.Should().Be("stable");
        official.Package.Target.Should().Be("Steam");
        official.Package.Installed.Should().BeTrue();
        official.Package.CanRemove.Should().BeFalse();
        var custom = toolItems.Should()
            .ContainSingle(item => item.Title == "Native Tool").Which;
        custom.Subtitle.Should().Contain("local custom tool")
            .And.Contain("Native-1");
        custom.Package!.Provider.Should().Be("custom");
        custom.Package.CanRemove.Should().BeFalse();
    }

    [Fact]
    public async Task SteamGamesRelateToToolRowsAndInUseBlocksRemoval()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteCompatMapping(steam, 105600, "ge_custom_mapping");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var folder = Path.Combine(tools, "GE-Test");
        WriteToolWithManifest(folder, "GE-Test", "ge_custom_mapping", "GE Custom");
        var state = Path.Combine(_root, "state");
        WriteManagedState(
            state, "ge-test", "GE-Test", "GE-Test", folder,
            sha512: new string('a', 128), provider: "ge-test", channel: "stable",
            architecture: ProtonArchitectures.Host);
        await using var host = await StartAsync(steam, tools, state);

        var provider = SurfaceOf(host);
        var surface = await provider.ReadAsync(CancellationToken.None);
        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        var tool = toolItems.Should().ContainSingle(item => item.Title == "GE Custom").Which;
        tool.Subtitle.Should().Contain("managed")
            .And.Contain("in use by 1 game");
        tool.Package!.Installed.Should().BeTrue();
        tool.Package.CanRemove.Should().BeFalse();
        var game = surface.Sections.Single(section => section.Id == "proton.games.steam")
            .Items.Should().ContainSingle().Which;
        game.Subtitle.Should().Be("GE Custom");
        game.GameId.Should().Be("steam:105600");
        game.RelatedItemId.Should().Be(tool.Id);

        provider.Should().BeAssignableTo<ISurfacePackageRemover>();
        var remover = (ISurfacePackageRemover)provider;
        var stages = new List<string>();
        Func<Task> remove = () => remover.RemoveAsync(
            tool.Id, tool.Package.Revision, stages.Add, CancellationToken.None);
        var refusal = await remove.Should().ThrowAsync<SurfaceEditException>();
        refusal.Which.Code.Should().Be("surface.remove-in-use");
        Directory.Exists(folder).Should().BeTrue();
        File.ReadAllText(Path.Combine(state, "managed.json")).Should().Contain("ge-test");
        stages.Should().NotContain("Removing managed build");
    }

    [Fact]
    public async Task SteamGameFormSubmitsReviewedMappingWithBackupReadBackAndStaleGuard()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteConfig(steam);
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test"), "GE-Test");
        WriteTool(Path.Combine(tools, "GE-Other"), "GE-Other");
        await using var host = await StartAsync(steam, tools);

        var provider = SurfaceOf(host);
        provider.Should().BeAssignableTo<ISurfaceFormProvider>();
        var forms = (ISurfaceFormProvider)provider;
        var row = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.games.steam").Items
            .Should().ContainSingle().Which;
        row.GameId.Should().Be("steam:105600");
        row.Form.Should().NotBeNull();
        var original = row.Form!;
        original.Revision!.Should().MatchRegex("^[0-9a-f]{128}$");
        original.Submit.Should().Be("Apply mapping");
        original.Effects.Should().Equal("write");
        var field = original.Fields.Should().ContainSingle().Which;
        field.Name.Should().Be("tool");
        field.Type.Should().Be("enum");
        field.Label.Should().Be("Compatibility tool");
        field.Default.Should().Be("Default");
        field.ReadOnly.Should().BeFalse();
        field.Choices!.Should().Contain("Default")
            .And.Contain("GE-Test")
            .And.Contain("GE-Other");

        await forms.SubmitAsync(
            new SurfaceFormRequest(
                "proton.tools",
                row.Id,
                original.Revision!,
                new Dictionary<string, string> { ["tool"] = "GE-Test" }),
            CancellationToken.None);

        var config = Path.Combine(steam, "config", "config.vdf");
        File.ReadAllText(config).Should().Contain("\"105600\"")
            .And.Contain("\"GE-Test\"");
        var backup = config + ".rook-backup";
        File.Exists(backup).Should().BeTrue();
        File.ReadAllText(backup).Should().Contain("CompatToolMapping")
            .And.NotContain("GE-Test");

        var refreshed = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.games.steam").Items
            .Should().ContainSingle().Which;
        refreshed.Subtitle.Should().Be("GE-Test");
        refreshed.RelatedItemId.Should().NotBeNull();
        refreshed.Form.Should().NotBeNull();
        var refreshedForm = refreshed.Form!;
        refreshedForm.Revision!.Should().NotBe(original.Revision!);
        refreshedForm.Fields.Should().ContainSingle().Which.Default.Should().Be("GE-Test");

        Func<Task> stale = () => forms.SubmitAsync(
            new SurfaceFormRequest(
                "proton.tools",
                row.Id,
                original.Revision!,
                new Dictionary<string, string> { ["tool"] = "GE-Other" }),
            CancellationToken.None);
        var staleRefusal = await stale.Should().ThrowAsync<SurfaceEditException>();
        staleRefusal.Which.Code.Should().Be("surface.form-stale");
        File.ReadAllText(config).Should().Contain("GE-Test").And.NotContain("GE-Other");

        await forms.SubmitAsync(
            new SurfaceFormRequest(
                "proton.tools",
                refreshed.Id,
                refreshedForm.Revision!,
                new Dictionary<string, string> { ["tool"] = "Default" }),
            CancellationToken.None);
        var cleared = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.games.steam").Items
            .Should().ContainSingle().Which;
        cleared.Subtitle.Should().Be("Default");
        File.ReadAllText(config).Should().NotContain("GE-Test");
    }

    [Fact]
    public async Task SteamGameFormRefusesInvalidValuesAndUnavailableCurrentIsNoOp()
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 105600, "Terraria", "Terraria");
        WriteCompatMapping(steam, 105600, "Missing-Tool");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Test"), "GE-Test");
        await using var host = await StartAsync(steam, tools);

        var provider = SurfaceOf(host);
        var forms = (ISurfaceFormProvider)provider;
        var row = (await provider.ReadAsync(CancellationToken.None))
            .Sections.Single(section => section.Id == "proton.games.steam").Items
            .Should().ContainSingle().Which;
        row.Form.Should().NotBeNull();
        var form = row.Form!;
        var field = form.Fields.Should().ContainSingle().Which;
        field.Default.Should().Be("Missing-Tool (not installed)");
        field.Choices!.Should().Contain("Default")
            .And.Contain("GE-Test")
            .And.Contain("Missing-Tool (not installed)");

        await forms.SubmitAsync(
            new SurfaceFormRequest(
                "proton.tools",
                row.Id,
                form.Revision!,
                new Dictionary<string, string> { ["tool"] = field.Default! }),
            CancellationToken.None);
        var config = Path.Combine(steam, "config", "config.vdf");
        File.Exists(config + ".rook-backup").Should().BeFalse();
        File.ReadAllText(config).Should().Contain("Missing-Tool");

        var invalid = new Dictionary<string, string>[]
        {
            new() { ["launchOptions"] = "-dx11 %command%" },
            new() { ["tool"] = "GE-Test", ["path"] = "/bin/sh" },
            new() { ["tool"] = "/usr/bin/GE-Test" },
            new() { ["tool"] = "-dx11 %command%" },
            new() { ["tool"] = "   " },
        };
        foreach (var values in invalid)
        {
            Func<Task> submit = () => forms.SubmitAsync(
                new SurfaceFormRequest("proton.tools", row.Id, form.Revision!, values),
                CancellationToken.None);
            var refusal = await submit.Should().ThrowAsync<SurfaceEditException>();
            refusal.Which.Code.Should().Be("surface.form-rejected");
        }

        File.ReadAllText(config).Should().Contain("Missing-Tool");
        File.Exists(config + ".rook-backup").Should().BeFalse();

        Func<Task> wrongSurface = () => forms.SubmitAsync(
            new SurfaceFormRequest(
                "steam.status",
                row.Id,
                form.Revision!,
                new Dictionary<string, string> { ["tool"] = "GE-Test" }),
            CancellationToken.None);
        (await wrongSurface.Should().ThrowAsync<SurfaceEditException>())
            .Which.Code.Should().Be("surface.item-not-found");

        Func<Task> unknown = () => forms.SubmitAsync(
            new SurfaceFormRequest(
                "proton.tools",
                "proton.game.steam.999",
                form.Revision!,
                new Dictionary<string, string> { ["tool"] = "GE-Test" }),
            CancellationToken.None);
        (await unknown.Should().ThrowAsync<SurfaceEditException>())
            .Which.Code.Should().Be("surface.item-not-found");
    }

    [Fact]
    public async Task ManagedToolRemovalRevalidatesRevisionOwnershipAndSucceeds()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var managedFolder = Path.Combine(tools, "GE-Old");
        Directory.CreateDirectory(managedFolder);
        File.WriteAllText(Path.Combine(managedFolder, "proton"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(
            Path.Combine(managedFolder, "compatibilitytool.vdf"),
            """
            "compatibilitytools" { "compat_tools" { "ge_old_mapping" { "install_path" "." "display_name" "GE Old" } } }
            """);
        var externalFolder = Path.Combine(tools, "External");
        WriteToolWithManifest(externalFolder, "Ext-1", "external_tool", "External Tool");
        var state = Path.Combine(_root, "state");
        WriteManagedState(
            state, "ge-old", "GE-Old", "GE-Old-FromState", managedFolder,
            sha512: new string('a', 128), provider: "proton-ge", channel: "stable",
            architecture: ProtonArchitectures.Host);
        var catalog = Path.Combine(_root, "empty-catalog.json");
        File.WriteAllText(catalog, """{"schemaVersion":1,"entries":[]}""");
        await using var host = await StartAsync(steam, tools, state, catalog: catalog);

        var provider = SurfaceOf(host);
        var surface = await provider.ReadAsync(CancellationToken.None);
        surface.Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which.Id.Should().Be("proton.no-offers");
        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        var managed = toolItems.Should().ContainSingle(item => item.Title == "GE Old").Which;
        managed.Subtitle.Should().Contain("managed")
            .And.Contain("GE-Old-FromState")
            .And.NotContain("in use");
        managed.Package!.Installed.Should().BeTrue();
        managed.Package.Target.Should().Be("Steam");
        managed.Package.CanRemove.Should().BeTrue();
        managed.Package.Version.Should().Be("GE-Old-FromState");
        var external = toolItems.Should().ContainSingle(item => item.Title == "External Tool").Which;
        external.Package!.CanRemove.Should().BeFalse();
        external.Subtitle.Should().Contain("local custom tool");

        var remover = (ISurfacePackageRemover)provider;
        var stale = await Assert.ThrowsAsync<SurfaceEditException>(() => remover.RemoveAsync(
            managed.Id, new string('a', 128), _ => { }, CancellationToken.None));
        stale.Code.Should().Be("surface.remove-stale");
        Directory.Exists(managedFolder).Should().BeTrue();

        var externalRefusal = await Assert.ThrowsAsync<SurfaceEditException>(() => remover.RemoveAsync(
            external.Id, external.Package.Revision, _ => { }, CancellationToken.None));
        externalRefusal.Code.Should().Be("surface.remove-rejected");
        Directory.Exists(externalFolder).Should().BeTrue();

        var stages = new List<string>();
        await remover.RemoveAsync(
            managed.Id, managed.Package.Revision, stages.Add, CancellationToken.None);
        Directory.Exists(managedFolder).Should().BeFalse();
        stages.Should().ContainInOrder("Validating managed build", "Removing managed build", "Completed");
        using (var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(state, "managed.json"))))
        {
            saved.RootElement.GetProperty("tools").GetArrayLength().Should().Be(0);
        }
        var after = await provider.ReadAsync(CancellationToken.None);
        after.Sections.Single(section => section.Id == "proton.tools").Items
            .Should().NotContain(item => item.Title == "GE Old");
        after.Sections.Single(section => section.Id == "proton.managed").Items
            .Should().ContainSingle(item => item.Id == "proton.no-managed-builds");
    }

    [Fact]
    public async Task OffersTargetSteamIncludeReleaseTagsAndSideBySideUpdatesByExactChannelAndArch()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Old"), "GE-Old");
        var state = Path.Combine(_root, "state");
        WriteManagedState(
            state, "ge-old", "GE-Old", "GE-Old", Path.Combine(tools, "GE-Old"),
            sha512: new string('a', 128), provider: "ge-test", channel: "stable",
            architecture: ProtonArchitectures.Host);
        var otherArchitecture = ProtonArchitectures.Host == ProtonArchitectures.X86_64
            ? ProtonArchitectures.Aarch64
            : ProtonArchitectures.X86_64;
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
                        id = "ge-other",
                        displayName = "GE Other",
                        folder = "GE-Other",
                        channel = "stable",
                        version = "GE-Other",
                        url = "https://example.test/org/repo/releases/download/v9.0.0/GE-Other.tar.gz",
                        sha512 = new string('c', 128),
                        bytes = 10L,
                        provider = "ge-test",
                        architecture = otherArchitecture,
                    },
                    new
                    {
                        id = "ge-new",
                        displayName = "GE New",
                        folder = "GE-New",
                        channel = "stable",
                        version = "GE-New",
                        url = "https://example.test/org/repo/releases/download/v2.0.0/GE-New.tar.gz",
                        sha512 = new string('b', 128),
                        bytes = 20L,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                    new
                    {
                        id = "ge-old",
                        displayName = "GE Old",
                        folder = "GE-Old",
                        channel = "stable",
                        version = "GE-Old",
                        url = "https://example.test/org/repo/releases/download/v1.0.0/GE-Old.tar.gz",
                        sha512 = new string('a', 128),
                        bytes = 10L,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state, catalog: catalog);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        var offers = surface.Sections.Single(section => section.Id == "proton.offers").Items;
        offers.Should().OnlyContain(item =>
            item.Package != null
            && item.Package.Target == "Steam"
            && item.Package.CanRemove == false);
        var old = offers.Should().ContainSingle(item => item.Id == "proton.offer.ge-old").Which;
        old.Package!.Installed.Should().BeTrue();
        old.Package.ReleaseTag.Should().Be("v1.0.0");
        old.Package.UpdateFrom.Should().BeNull();
        var update = offers.Should().ContainSingle(item => item.Id == "proton.offer.ge-new").Which;
        update.Package!.Installed.Should().BeFalse();
        update.Package.Compatible.Should().BeTrue();
        update.Package.UpdateFrom.Should().Be("GE-Old");
        update.Package.ReleaseTag.Should().Be("v2.0.0");
        update.Subtitle.Should().Contain("update for GE-Old");
        var other = offers.Should().ContainSingle(item => item.Id == "proton.offer.ge-other").Which;
        other.Package!.UpdateFrom.Should().BeNull(
            "an offer for another architecture is not an update for this tool");
        other.Package.Compatible.Should().BeFalse();
    }

    [Theory]
    [InlineData("dwproton-11.0-9", true)]
    [InlineData("dwproton-11.0-20", false)]
    [InlineData("dwproton-11.0-21", false)]
    [InlineData("dwproton-11.0-9-rc", false)]
    public async Task LatestAliasUsesReleaseVersionNotFolderAndExcludesSteamRuntimes(string version, bool update)
    {
        var steam = Path.Combine(_root, "steam");
        WriteInstalled(steam, 100, "Steam Linux Runtime 2.0 (soldier)", "SteamLinuxRuntime_soldier");
        WriteInstalled(steam, 101, "Proton Drive", "Drive");
        var tools = Path.Combine(steam, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "DW-Proton Latest"), version);
        var catalog = Path.Combine(_root, "catalog.json");
        File.WriteAllText(catalog, $$"""
            {"schemaVersion":1,"entries":[{
              "id":"dw-proton-11.0-20","displayName":"DW-Proton 11.0-20","folder":"DW-Proton-11.0-20",
              "channel":"stable","version":"11.0-20","provider":"dw-proton","architecture":"{{ProtonArchitectures.Host}}",
              "url":"https://example.test/releases/download/dwproton-11.0-20/archive.tar.xz",
              "sha512":"{{new string('b', 128)}}","bytes":20
            }]}
            """);
        await using var host = await StartAsync(steam, tools, Path.Combine(_root, "state"), catalog: catalog);
        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        surface.Sections.Single(s => s.Id == "proton.games.steam").Items
            .Should().ContainSingle().Which.Title.Should().Be("Proton Drive");
        surface.Sections.Single(s => s.Id == "proton.offers").Items.Single()
            .Package!.UpdateFrom.Should().Be(update ? version : null);
    }

    [Fact]
    public async Task ExternalInstalledCatalogToolGetsSideBySideUpdateOffer()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Old"), "GE-Old");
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
                        id = "ge-new",
                        displayName = "GE New",
                        folder = "GE-New",
                        channel = "stable",
                        version = "GE-New",
                        url = "https://example.test/org/repo/releases/download/v2.0.0/GE-New.tar.gz",
                        sha512 = new string('b', 128),
                        bytes = 20L,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                    new
                    {
                        id = "ge-old",
                        displayName = "GE Old",
                        folder = "GE-Old",
                        channel = "stable",
                        version = "GE-Old",
                        url = "https://example.test/org/repo/releases/download/v1.0.0/GE-Old.tar.gz",
                        sha512 = new string('a', 128),
                        bytes = 10L,
                        provider = "ge-test",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(
            steam, tools, Path.Combine(_root, "state"), catalog: catalog);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        var tool = surface.Sections.Single(section => section.Id == "proton.tools").Items
            .Should().ContainSingle(item => item.Title == "GE-Old").Which;
        tool.Package!.CanRemove.Should().BeFalse();
        tool.Package.Provider.Should().Be("ge-test");
        var update = surface.Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle(item => item.Package!.UpdateFrom != null).Which;
        update.Id.Should().Be("proton.offer.ge-new");
        update.Package!.UpdateFrom.Should().Be("GE-Old");
    }

    [Fact]
    public async Task ExternalInstalledCatalogToolsHideBlockedOffersAndKeepReleaseNotes()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-Proton11-19"), "GE-Proton11-19");
        WriteTool(
            Path.Combine(tools, "Proton-CachyOS-11.0-20261204-slr"),
            "11.0-20261204-slr");
        await using var host = await StartAsync(steam, tools);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        var ge = toolItems.Should()
            .ContainSingle(item => item.Title == "GE-Proton11-19").Which;
        ge.Package!.Installed.Should().BeTrue();
        ge.Package.CanRemove.Should().BeFalse("external tools remain unowned");
        ge.Package.ReleaseTag.Should().Be("GE-Proton11-19");
        var cachyos = toolItems.Should()
            .ContainSingle(item => item.Title == "Proton-CachyOS-11.0-20261204-slr").Which;
        cachyos.Package!.Installed.Should().BeTrue();
        cachyos.Package.CanRemove.Should().BeFalse("external tools remain unowned");
        cachyos.Package.ReleaseTag.Should().Be("cachyos-11.0-20261204-slr");

        var offers = surface.Sections.Single(section => section.Id == "proton.offers").Items;
        offers.Should().NotContain(item => item.Id == "proton.offer.ge-proton-11-19");
        offers.Should().NotContain(item =>
            item.Id == "proton.offer.proton-cachyos-11.0-20261204-slr");
        offers.Should().Contain(item => item.Id == "proton.offer.ge-proton-11-18");
        offers.Should().Contain(item =>
            item.Id == "proton.offer.proton-cachyos-11.0-20261203-slr");
        offers.Should().Contain(item =>
            item.Id == "proton.offer.proton-cachyos-11.0-20261205-base-12-g72665dd1");
    }

    [Fact]
    public async Task ExternalOfferSuppressionRequiresExactDestinationAndCatalogIdentity()
    {
        var steam = Path.Combine(_root, "steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        WriteTool(Path.Combine(tools, "GE-ExactExternal"), "11.0-shared");
        WriteTool(Path.Combine(tools, "GE-Copy"), "11.0-shared");
        WriteTool(
            Path.Combine(steam, "steamapps", "common", "GE-SteamPresence"),
            "11.0-shared");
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
                        id = "ge-exact-external",
                        displayName = "GE Exact External",
                        folder = "GE-ExactExternal",
                        channel = "stable",
                        version = "11.0-shared",
                        url = "https://example.test/org/repo/releases/download/11.0-shared/GE-ExactExternal.tar.gz",
                        sha512 = new string('a', 128),
                        bytes = 10L,
                        provider = "proton-ge",
                        architecture = ProtonArchitectures.Host,
                    },
                    new
                    {
                        id = "ge-separate-catalog",
                        displayName = "GE Separate",
                        folder = "GE-Separate",
                        channel = "stable",
                        version = "11.0-shared",
                        url = "https://example.test/org/repo/releases/download/11.0-shared/GE-Separate.tar.gz",
                        sha512 = new string('b', 128),
                        bytes = 20L,
                        provider = "proton-ge",
                        architecture = ProtonArchitectures.Host,
                    },
                    new
                    {
                        id = "ge-steam-presence",
                        displayName = "GE Steam Presence",
                        folder = "GE-SteamPresence",
                        channel = "stable",
                        version = "11.0-shared",
                        url = "https://example.test/org/repo/releases/download/11.0-shared/GE-SteamPresence.tar.gz",
                        sha512 = new string('c', 128),
                        bytes = 30L,
                        provider = "proton-ge",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(
            steam, tools, Path.Combine(_root, "state"), catalog: catalog);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        var toolItems = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        var exact = toolItems.Should()
            .ContainSingle(item => item.Title == "GE-ExactExternal").Which;
        exact.Package!.CanRemove.Should().BeFalse();
        exact.Package.ReleaseTag.Should().Be("11.0-shared");
        var copy = toolItems.Should()
            .ContainSingle(item => item.Title == "GE-Copy").Which;
        copy.Package!.ReleaseTag.Should().BeNull("a same-version copy has no catalog identity");
        var steamPresence = toolItems.Should()
            .ContainSingle(item => item.Title == "GE-SteamPresence").Which;
        steamPresence.Subtitle.Should().Contain("Steam built-in");
        steamPresence.Package!.ReleaseTag.Should().BeNull(
            "external Steam presence is not installed at the catalog destination");

        var offers = surface.Sections.Single(section => section.Id == "proton.offers").Items;
        offers.Should().NotContain(item => item.Id == "proton.offer.ge-exact-external");
        offers.Should().Contain(item => item.Id == "proton.offer.ge-separate-catalog");
        offers.Should().Contain(item => item.Id == "proton.offer.ge-steam-presence");
    }

    [Fact]
    public async Task NativeCompatibilityToolArchiveWithoutProtonInstallsAndBecomesRemovable()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var state = Path.Combine(_root, "state");
        var cache = Path.Combine(_root, "cache");
        var archive = Path.Combine(_root, "luxtorpeda-v1.tar.gz");
        WriteNativeArchive(archive, "luxtorpeda", "v77.1.0");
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
                        id = "luxtorpeda-v1",
                        displayName = "Luxtorpeda",
                        folder = "Luxtorpeda-v1",
                        channel = "stable",
                        version = "v77.1.0",
                        url = new Uri(archive).AbsoluteUri,
                        sha512 = hash,
                        bytes = new FileInfo(archive).Length,
                        provider = "luxtorpeda",
                        architecture = ProtonArchitectures.Host,
                    },
                },
            }));
        await using var host = await StartAsync(steam, tools, state, cache, catalog);

        var provider = SurfaceOf(host);
        var surface = await provider.ReadAsync(CancellationToken.None);
        var offer = surface.Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        offer.Package.Should().NotBeNull();
        var installer = (ISurfacePackageInstaller)provider;
        var stages = new List<string>();
        await installer.InstallAsync(
            offer.Id, offer.Package!.Revision, stages.Add, CancellationToken.None);

        var script = Path.Combine(tools, "Luxtorpeda-v1", "luxtorpeda.sh");
        File.Exists(script).Should().BeTrue();
        if (!OperatingSystem.IsWindows())
        {
            (File.GetUnixFileMode(script) & UnixFileMode.UserExecute)
                .Should().NotBe((UnixFileMode)0);
        }
        stages.Should().ContainInOrder("Extracting archive", "Installing build", "Completed");
        var updated = await provider.ReadAsync(CancellationToken.None);
        var tool = updated.Sections.Single(section => section.Id == "proton.tools").Items
            .Should().ContainSingle(item => item.Title == "Luxtorpeda").Which;
        tool.Subtitle.Should().Contain("managed").And.Contain("v77.1.0");
        tool.Package!.Installed.Should().BeTrue();
        tool.Package.CanRemove.Should().BeTrue();
        tool.Package.Provider.Should().Be("luxtorpeda");
        var installed = updated.Sections.Single(section => section.Id == "proton.offers").Items
            .Should().ContainSingle().Which;
        installed.Package!.Installed.Should().BeTrue();
        installed.Package.UpdateFrom.Should().BeNull();
    }

    [Fact]
    public async Task RookSectionsStaySeparateWhenSteamIsMissing()
    {
        var steam = Path.Combine(_root, "missing-steam");
        var tools = Path.Combine(_root, "compatibilitytools.d");
        var catalog = Path.Combine(_root, "empty-catalog.json");
        File.WriteAllText(catalog, """{"schemaVersion":1,"entries":[]}""");
        var services = new ModuleServices();
        services.Provide<ILibraryRecipeAuthority>(new StubRecipeAuthority());
        await using var host = await StartAsync(
            steam, tools, Path.Combine(_root, "state"), catalog: catalog, services: services);

        var surface = await SurfaceOf(host).ReadAsync(CancellationToken.None);
        surface.Sections.Select(section => section.Id).Should().Equal(
            "proton.tools", "proton.managed", "proton.catalog", "proton.offers",
            "proton.rook.tools", "proton.rook.offers", "proton.games.rook");
        var steamTools = surface.Sections.Single(section => section.Id == "proton.tools").Items;
        steamTools.Should().ContainSingle(item => item.Id == "proton.no-tools"
            && item.Subtitle!.Contains("Steam was not found"));
        var steamManaged = surface.Sections.Single(section => section.Id == "proton.managed").Items;
        steamManaged.Should().ContainSingle(item => item.Id == "proton.no-managed-builds");
        var rookOffers = surface.Sections.Single(section => section.Id == "proton.rook.offers").Items;
        rookOffers.Should().NotBeEmpty();
        rookOffers.Where(item => item.Package is not null).Should().OnlyContain(item =>
            item.Package!.Target == "Rook");
        foreach (var section in surface.Sections.Where(section =>
            !section.Id.StartsWith("proton.rook.", StringComparison.Ordinal)
            && section.Id != "proton.games.rook"))
        {
            section.Items.Should().NotContain(item => item.Package != null,
                "Steam and its configured catalog are empty");
        }
        surface.Sections.SelectMany(section => section.Items)
            .Select(item => item.Id).Should().OnlyHaveUniqueItems();
    }

    private static IModuleSurfaceProvider SurfaceOf(ModuleTestHost host) =>
        host.Services.Find<IModuleSurfaceRegistry>()!.Snapshot()
            .Should().ContainSingle(registration => registration.Provider is ProtonSurfaceProvider)
            .Which.Provider;

    private async Task<ModuleTestHost> StartAsync(
        string steam,
        string tools,
        string? state = null,
        string? cache = null,
        string? catalog = null,
        ModuleServices? services = null) =>
        await ModuleTestHost.StartAsync(new ProtonModule(), new ModuleTestHostOptions
        {
            Configuration = Configuration(steam, tools, state, cache, catalog),
            Settings = Settings,
            Services = services,
        });

    private static readonly string[] Settings =
    [
        "RELIB_STEAM_ROOT", "RL_STEAM_ROOT", "RL_STEAM_HOME",
        "RL_PROTON_TOOLS", "RL_PROTON_STATE", "RL_PROTON_CACHE", "RL_PROTON_CATALOG",
        "RL_PROTON_CATALOG_CACHE",
        "RL_RUNNERS_ROOT", "RL_RUNNERS_CACHE", "RL_RUNNERS_CATALOG",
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
            ["RL_RUNNERS_ROOT"] = Path.Combine(_root, "runners"),
            ["RL_RUNNERS_CACHE"] = Path.Combine(_root, "runner-cache"),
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
                ["RL_RUNNERS_ROOT"] = Path.Combine(_root, "runners"),
                ["RL_RUNNERS_CACHE"] = Path.Combine(_root, "runner-cache"),
            }).WithSettings(Settings);

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").Clone();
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

    private static void WriteToolWithManifest(
        string root,
        string versionLine,
        string internalName,
        string displayName)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "proton"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(root, "version"), versionLine + "\n");
        File.WriteAllText(
            Path.Combine(root, "compatibilitytool.vdf"),
            $$"""
            "compatibilitytools"
            {
                "compat_tools"
                {
                    "{{internalName}}"
                    {
                        "install_path" "."
                        "display_name" "{{displayName}}"
                        "from_oslist" "windows"
                        "to_oslist" "linux"
                    }
                }
            }
            """);
    }

    private static void WriteCompatMapping(string root, uint appId, string tool)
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
                                "{{appId}}" { "name" "{{tool}}" "config" "" "priority" "250" }
                            }
                        }
                    }
                }
            }
            """);
    }

    private static void WriteManagedState(
        string state,
        string id,
        string folder,
        string version,
        string path,
        string sha512,
        string provider,
        string channel,
        string architecture)
    {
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
                        id,
                        folder,
                        version,
                        url = "file:///unused",
                        sha512,
                        bytes = 0L,
                        installedAt = "2026-01-01T00:00:00+00:00",
                        path,
                        provider,
                        channel,
                        architecture,
                    },
                },
            }));
    }

    private static void WriteNativeArchive(string path, string folder, string version)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        WriteEntry(
            tar,
            $"{folder}/compatibilitytool.vdf",
            """
            "compatibilitytools"
            {
                "compat_tools"
                {
                    "luxtorpeda"
                    {
                        "install_path" "."
                        "display_name" "Luxtorpeda"
                        "from_oslist" "windows"
                        "to_oslist" "linux"
                    }
                }
            }
            """);
        WriteEntry(
            tar,
            $"{folder}/toolmanifest.vdf",
            """
            "manifest"
            {
                "version" "2"
                "commandline" "/luxtorpeda.sh %verb%"
            }
            """);
        WriteEntry(tar, $"{folder}/luxtorpeda.sh", "#!/bin/sh\nexit 0\n");
        WriteEntry(tar, $"{folder}/version", version + "\n");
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
