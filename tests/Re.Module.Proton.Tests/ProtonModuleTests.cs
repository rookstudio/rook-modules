using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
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
        };
        if (catalog is not null)
            values["RL_PROTON_CATALOG"] = catalog;
        return values;
    }

    private static ModuleOptions Options(string steam) =>
        new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RELIB_STEAM_ROOT"] = steam,
                ["RL_PROTON_TOOLS"] = Path.Combine(steam, "compatibilitytools.d"),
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
