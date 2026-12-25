using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Re.Abi;
using Re.Application;
using Re.Application.Operations;
using Re.Application.Play;
using Re.Kernel.Contracts;
using Re.Module.Proton.Compatibility;
using Re.Module.Library.Import;
using Re.Module.Library.Install;
using Re.Module.Library.Local;
using Re.Module.Library.Metadata;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;
using Re.Testing;

namespace Re.Module.Library.Tests;

public sealed class LibraryModuleTests
{
    [Fact]
    public void CoreConformanceDeclaresTheUnifiedSurface()
    {
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        services.Provide(new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)).WithSettings([]));

        var report = ModuleConformance.Inspect(new LibraryModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
        report.Commands
            .Select(type => type.GetCustomAttributes(typeof(CommandAttribute), false)
                .Cast<CommandAttribute>()
                .Single().Id)
            .Should().BeEquivalentTo(
            [
                "re.product/library.list",
                "re.product/library.show",
                "re.product/library.organize",
                "re.product/library.play",
                "re.product/library.running",
                "re.product/library.sessions",
                "re.product/library.stop",
                "re.product/library.collection.list",
                "re.product/library.collection.add",
                "re.product/library.collection.rename",
                "re.product/library.collection.remove",
                "re.product/library.collection.member",
            ]);
        new LibraryModule().Groups.Should().ContainSingle().Which.Rank.Should().Be(35);
    }

    [Fact]
    public void LocalConformanceDeclaresTheRecipeSurface()
    {
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        services.Provide(new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)).WithSettings([]));

        var report = ModuleConformance.Inspect(
            new LocalLibraryModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
        report.Commands
            .Select(type => type.GetCustomAttributes(typeof(CommandAttribute), false)
                .Cast<CommandAttribute>()
                .Single().Id)
            .Should().BeEquivalentTo(
            [
                "re.product/library.add",
                "re.product/library.status",
                "re.product/library.set",
                "re.product/library.profile.add",
                "re.product/library.profile.set",
                "re.product/library.profile.remove",
                "re.product/library.profile.use",
                "re.product/library.export",
                "re.product/library.remove",
                "re.product/library.scan",
            ]);
        new LocalLibraryModule().Groups.Should().ContainSingle().Which.Rank.Should().Be(35);
    }

    [Fact]
    public void OptionalLibraryModulesDeclareTheirOwnSurface()
    {
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        services.Provide(new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)).WithSettings([]));
        services.Provide<ILibraryRecipeAuthority>(new StubRecipeAuthority());

        var compat = ModuleConformance.Inspect(
            new ProtonCompatibilityModule(), services, ModuleKind.Extension);
        compat.IsValid.Should().BeTrue(
            string.Join("; ", compat.Issues.Select(issue => issue.Message)));
        compat.Commands.Select(CommandId).Should().BeEquivalentTo(
        [
            "re.product/library.runner.list",
            "re.product/library.runner.catalog",
            "re.product/library.runner.update",
            "re.product/library.runner.install",
            "re.product/library.runner.remove",
            "re.product/library.prefix.init",
            "re.product/library.prefix.winetricks",
            "re.product/library.prefix.winecfg",
            "re.product/library.prefix.regedit",
            "re.product/library.component.list",
            "re.product/library.component.install",
            "re.product/library.component.remove",
            "re.product/library.component.apply",
            "re.product/library.component.revert",
            "re.product/library.component.status",
        ]);

        var import = ModuleConformance.Inspect(
            new ImportLibraryModule(), services, ModuleKind.Extension);
        import.IsValid.Should().BeTrue(
            string.Join("; ", import.Issues.Select(issue => issue.Message)));
        import.Commands.Select(CommandId).Should().BeEquivalentTo(
            ["re.product/library.import"]);

        var install = ModuleConformance.Inspect(
            new InstallLibraryModule(), services, ModuleKind.Extension);
        install.IsValid.Should().BeTrue(
            string.Join("; ", install.Issues.Select(issue => issue.Message)));
        install.Commands.Select(CommandId).Should().BeEquivalentTo(
        [
            "re.product/library.install.plan",
            "re.product/library.install.run",
            "re.product/library.install.status",
            "re.product/library.install.repair",
            "re.product/library.install.uninstall",
            "re.product/library.install.verify",
        ]);

        var metadata = ModuleConformance.Inspect(
            new MetadataLibraryModule(), services, ModuleKind.Extension);
        metadata.IsValid.Should().BeTrue(
            string.Join("; ", metadata.Issues.Select(issue => issue.Message)));
        metadata.Commands.Select(CommandId).Should().BeEquivalentTo(
        [
            "re.product/library.artwork.cache",
            "re.product/library.metadata.fetch",
        ]);
    }

    private static string CommandId(Type type) =>
        type.GetCustomAttributes(typeof(CommandAttribute), false)
            .Cast<CommandAttribute>()
            .Single().Id;

    [Fact]
    public void ConformanceDoesNotRequireTheProcessSessionSeam()
    {
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        services.Provide(new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)).WithSettings([]));

        services.Find<IProcessSessions>().Should().BeNull();
        var report = ModuleConformance.Inspect(new LibraryModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
    }

    [Fact]
    public async Task UnifiedListShowsModuleGamesAndLocalRecipes()
    {
        await using var host = await StartAsync(new ModuleServices());
        host.GameStatuses.Add(new FakeGameStatus("eco:test", "Test Game"));

        var add = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var list = await host.RunAsync("--json", "library", "list", "--refresh");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var games = Payload(list.StandardOutput).GetProperty("games").EnumerateArray().ToArray();
        games.Should().Contain(entry => entry.GetProperty("id").GetString() == "eco:test"
            && entry.GetProperty("source").GetString() == "module"
            && entry.GetProperty("targets").GetArrayLength() == 1);
        games.Should().Contain(entry => entry.GetProperty("id").GetString() == "demo"
            && entry.GetProperty("gameId").GetString() == "library:demo"
            && entry.GetProperty("source").GetString() == "local"
            && entry.GetProperty("targets").GetArrayLength() == 1);
    }

    [Fact]
    public async Task ShowReturnsTargetsAndCapabilitiesForAGameEntry()
    {
        await using var host = await StartAsync(new ModuleServices());
        host.GameStatuses.Add(new FakeGameStatus("eco:test", "Test Game"));

        var show = await host.RunAsync("--json", "library", "show", "eco:test");

        show.Succeeded.Should().BeTrue(show.StandardOutput + show.StandardError);
        var entry = Payload(show.StandardOutput).GetProperty("entry");
        entry.GetProperty("id").GetString().Should().Be("eco:test");
        entry.GetProperty("targets").EnumerateArray().Single()
            .GetProperty("id").GetString().Should().Be("main");
        entry.GetProperty("capabilities").EnumerateArray()
            .Select(value => value.GetString()).Should().Contain("launch");
    }

    [Fact]
    public async Task OverlayOrganizesAnyGameAndSurvivesAListRead()
    {
        await using var host = await StartAsync(new ModuleServices());
        host.GameStatuses.Add(new FakeGameStatus("eco:test", "Test Game"));

        var organize = await host.RunAsync(
            "--json", "library", "organize", "eco:test",
            "--favorite", "--categories", "rpg,action", "--tags", "favorite",
            "--notes", "remember this");
        organize.Succeeded.Should().BeTrue(organize.StandardOutput + organize.StandardError);
        var organized = Payload(organize.StandardOutput).GetProperty("entry");
        organized.GetProperty("favorite").GetBoolean().Should().BeTrue();
        organized.GetProperty("categories").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["rpg", "action"]);
        organized.GetProperty("notes").GetString().Should().Be("remember this");

        var list = await host.RunAsync("--json", "library", "list", "--refresh");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var entry = Payload(list.StandardOutput).GetProperty("games").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "eco:test");
        entry.GetProperty("favorite").GetBoolean().Should().BeTrue();
        entry.GetProperty("tags").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["favorite"]);

        var clear = await host.RunAsync(
            "--json", "library", "organize", "eco:test", "--no-favorite", "--clear-notes");
        clear.Succeeded.Should().BeTrue(clear.StandardOutput + clear.StandardError);
        var cleared = Payload(clear.StandardOutput).GetProperty("entry");
        cleared.GetProperty("favorite").GetBoolean().Should().BeFalse();
        cleared.GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task StoreCompanionResolvesToItsGameWithoutHidingOtherStores()
    {
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);
        host.GameStatuses.Add(new FakeGameStatus("eco:base", "Base", "play")
        {
            Source = GameCardSources.Module, ExternalIdentity = new("store-app", "1"), Companion = "2",
        });
        foreach (var store in new[] { "store-app", "other-app" })
            host.GameStatuses.Add(new FakeGameStatus(store + ":2", "Helper", "play")
            {
                Source = GameCardSources.Store, ExternalIdentity = new(store, "2"),
            });
        var list = await host.RunAsync("--json", "library", "list", "--refresh");
        list.Succeeded.Should().BeTrue(list.StandardError);
        Payload(list.StandardOutput).GetProperty("games").EnumerateArray()
            .Select(g => g.GetProperty("gameId").GetString()).Should().BeEquivalentTo(["eco:base", "other-app:2"]);
        var edit = await host.RunAsync("--json", "library", "organize", "store-app:2", "--favorite");
        edit.Succeeded.Should().BeTrue(edit.StandardError);
        Payload(edit.StandardOutput).GetProperty("entry").GetProperty("gameId").GetString().Should().Be("eco:base");
    }

    [Fact]
    public async Task OrganizeAliasWritesTheCanonicalWinnerAndPreservesOverlayPrecedence()
    {
        var store = new InMemoryStore();
        var services = new ModuleServices();
        services.Provide<IStore>(store);
        await using var host = await StartAsync(services);
        var identity = new GameExternalIdentity(
            "store-app", "105600");
        host.GameStatuses.Add(new FakeGameStatus(
            "steam:105600", "Terraria", "rl steam play 105600 --allow-launch")
        {
            Source = GameCardSources.Store,
            Kind = "store",
            OwningStore = "steam",
            ExternalIdentity = identity,
        });
        host.GameStatuses.Add(new FakeGameStatus(
            "eco:terraria", "Terraria", "rl recipe play terraria")
        {
            Source = GameCardSources.Recipe,
            Kind = "recipe",
            ExternalIdentity = identity,
        });
        var overlay = new LibraryOverlayRepository(store);
        await overlay.UpdateAsync(
            "eco:terraria",
            current => (current ?? new LibraryOverlayEntry("eco:terraria")) with
            {
                Favorite = false,
                Notes = "winner note",
            });
        await overlay.UpdateAsync(
            "steam:105600",
            current => (current ?? new LibraryOverlayEntry("steam:105600")) with
            {
                Favorite = true,
                Categories = ["casual"],
                Tags = ["old"],
                Notes = "loser note",
            });

        var list = await host.RunAsync("--json", "library", "list", "--refresh");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var game = Payload(list.StandardOutput).GetProperty("games").EnumerateArray()
            .Should().ContainSingle().Subject;
        game.GetProperty("gameId").GetString().Should().Be("eco:terraria");
        game.GetProperty("source").GetString().Should().Be(GameCardSources.Recipe);
        game.GetProperty("favorite").GetBoolean().Should().BeFalse();
        game.GetProperty("notes").GetString().Should().Be("winner note");
        game.GetProperty("categories").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["casual"]);
        game.GetProperty("tags").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["old"]);

        var organize = await host.RunAsync(
            "--json", "library", "organize", "steam:105600", "--notes", "from alias");
        organize.Succeeded.Should().BeTrue(organize.StandardOutput + organize.StandardError);
        var organized = Payload(organize.StandardOutput).GetProperty("entry");
        organized.GetProperty("gameId").GetString().Should().Be("eco:terraria");
        organized.GetProperty("notes").GetString().Should().Be("from alias");
        organized.GetProperty("favorite").GetBoolean().Should().BeFalse();
        organized.GetProperty("categories").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["casual"]);
        (await overlay.GetAsync("eco:terraria"))!.Notes.Should().Be("from alias");
        (await overlay.GetAsync("steam:105600")).Should().BeNull(
            "the losing alias overlay is migrated into the canonical winner and removed");

        var clear = await host.RunAsync(
            "--json", "library", "organize", "eco:terraria", "--clear-notes");
        clear.Succeeded.Should().BeTrue(clear.StandardOutput + clear.StandardError);
        Payload(clear.StandardOutput).GetProperty("entry")
            .GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);
        var after = await host.RunAsync("--json", "library", "list", "--refresh");
        after.Succeeded.Should().BeTrue(after.StandardOutput + after.StandardError);
        Payload(after.StandardOutput).GetProperty("games").EnumerateArray().Single()
            .GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);

        var play = await host.RunAsync("--json", "library", "play", "steam:105600");
        play.Succeeded.Should().BeTrue(play.StandardOutput + play.StandardError);
        var playEntry = Payload(play.StandardOutput).GetProperty("entry");
        playEntry.GetProperty("id").GetString().Should().Be("eco:terraria");
        playEntry.GetProperty("next").GetString().Should().Be("rl recipe play terraria");
    }

    [Fact]
    public async Task LocalSetAndOrganizeWriteTheSameOverlay()
    {
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--favorite", "--sort-name", "zzz", "--category", "rpg", "--tag", "coop",
            "--notes", "hello");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);
        var added = Payload(add.StandardOutput);
        added.GetProperty("favorite").GetBoolean().Should().BeTrue();
        added.GetProperty("sortName").GetString().Should().Be("zzz");
        added.GetProperty("categories")[0].GetString().Should().Be("rpg");
        added.GetProperty("tags")[0].GetString().Should().Be("coop");
        added.GetProperty("notes").GetString().Should().Be("hello");

        var set = await host.RunAsync(
            "--json", "library", "set", "demo", "--favorite", "--hidden",
            "--sort-name", "aaa", "--category", "sim", "--tag", "solo",
            "--notes", "set note");
        set.Succeeded.Should().BeTrue(set.StandardOutput + set.StandardError);
        var setPayload = Payload(set.StandardOutput);
        setPayload.GetProperty("favorite").GetBoolean().Should().BeTrue();
        setPayload.GetProperty("hidden").GetBoolean().Should().BeTrue();
        setPayload.GetProperty("sortName").GetString().Should().Be("aaa");
        setPayload.GetProperty("categories")[0].GetString().Should().Be("sim");
        setPayload.GetProperty("tags")[0].GetString().Should().Be("solo");
        setPayload.GetProperty("notes").GetString().Should().Be("set note");

        var list = await host.RunAsync(
            "--json", "library", "list", "--refresh", "--include-hidden");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var entry = Payload(list.StandardOutput).GetProperty("games").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "demo");
        entry.GetProperty("favorite").GetBoolean().Should().BeTrue();
        entry.GetProperty("hidden").GetBoolean().Should().BeTrue();
        entry.GetProperty("sortName").GetString().Should().Be("aaa");
        entry.GetProperty("categories")[0].GetString().Should().Be("sim");

        var organized = await host.RunAsync(
            "--json", "library", "organize", "demo", "--no-favorite", "--no-hidden",
            "--clear-notes");
        organized.Succeeded.Should().BeTrue(organized.StandardOutput + organized.StandardError);
        var organizedPayload = Payload(organized.StandardOutput).GetProperty("entry");
        organizedPayload.GetProperty("favorite").GetBoolean().Should().BeFalse();
        organizedPayload.GetProperty("hidden").GetBoolean().Should().BeFalse();
        organizedPayload.GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);

        var status = await host.RunAsync("--json", "library", "status", "demo");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("favorite").GetBoolean().Should().BeFalse();
        statusPayload.GetProperty("hidden").GetBoolean().Should().BeFalse();
        statusPayload.GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);
        statusPayload.GetProperty("categories")[0].GetString().Should().Be("sim");

        var cleared = await host.RunAsync(
            "--json", "library", "set", "demo",
            "--clear", "sort-name,categories,tags,notes");
        cleared.Succeeded.Should().BeTrue(cleared.StandardOutput + cleared.StandardError);
        var clearedPayload = Payload(cleared.StandardOutput);
        clearedPayload.GetProperty("sortName").ValueKind.Should().Be(JsonValueKind.Null);
        clearedPayload.GetProperty("categories").GetArrayLength().Should().Be(0);
        clearedPayload.GetProperty("tags").GetArrayLength().Should().Be(0);
        clearedPayload.GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task LocalSetInvalidatesTheCatalogCache()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var first = await host.RunAsync("--json", "library", "list", "--refresh");
        first.Succeeded.Should().BeTrue(first.StandardOutput + first.StandardError);
        Payload(first.StandardOutput).GetProperty("games")[0]
            .GetProperty("favorite").GetBoolean().Should().BeFalse();

        var set = await host.RunAsync(
            "library", "set", "demo", "--favorite", "--notes", "fresh");
        set.Succeeded.Should().BeTrue(set.StandardOutput + set.StandardError);

        var second = await host.RunAsync("--json", "library", "list");
        second.Succeeded.Should().BeTrue(second.StandardOutput + second.StandardError);
        var entry = Payload(second.StandardOutput).GetProperty("games").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "demo");
        entry.GetProperty("favorite").GetBoolean().Should().BeTrue();
        entry.GetProperty("notes").GetString().Should().Be("fresh");
    }

    [Fact]
    public async Task OrganizeAndSetShareArtworkPrecedence()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var first = Path.Combine(root, "first.png");
        var second = Path.Combine(root, "second.png");
        await File.WriteAllBytesAsync(first, TinyPng());
        await File.WriteAllBytesAsync(second, TinyPng());
        await using var host = await StartAsync(new ModuleServices());

        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--logo", first)).Succeeded.Should().BeTrue();
        Payload((await host.RunAsync("--json", "library", "status", "demo")).StandardOutput)
            .GetProperty("logoPath").GetString().Should().Be(first);

        (await host.RunAsync(
            "library", "organize", "demo", "--logo", second))
            .Succeeded.Should().BeTrue();
        Payload((await host.RunAsync("--json", "library", "status", "demo")).StandardOutput)
            .GetProperty("logoPath").GetString().Should().Be(second);

        (await host.RunAsync("library", "set", "demo", "--logo", first))
            .Succeeded.Should().BeTrue();
        Payload((await host.RunAsync("--json", "library", "status", "demo")).StandardOutput)
            .GetProperty("logoPath").GetString().Should().Be(first);

        (await host.RunAsync("library", "organize", "demo", "--clear-artwork"))
            .Succeeded.Should().BeTrue();
        Payload((await host.RunAsync("--json", "library", "status", "demo")).StandardOutput)
            .GetProperty("logoPath").GetString().Should().Be(first);

        (await host.RunAsync("library", "set", "demo", "--clear", "logo"))
            .Succeeded.Should().BeTrue();
        Payload((await host.RunAsync("--json", "library", "status", "demo")).StandardOutput)
            .GetProperty("logoPath").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task ExportIncludesTheUserOverlay()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "library.json");
        await using var host = await StartAsync(new ModuleServices());

        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();
        (await host.RunAsync(
            "library", "set", "demo", "--favorite", "--notes", "exported"))
            .Succeeded.Should().BeTrue();

        var export = await host.RunAsync("library", "export", "--output", path, "--yes");
        export.Succeeded.Should().BeTrue(export.StandardOutput + export.StandardError);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var game = document.RootElement.GetProperty("games")[0];
        game.GetProperty("favorite").GetBoolean().Should().BeTrue();
        game.GetProperty("notes").GetString().Should().Be("exported");
    }

    [Fact]
    public async Task LocalRecipePublishesItsProfilesAsTargets()
    {
        await using var host = await StartAsync(new ModuleServices());
        await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true");
        await host.RunAsync(
            "--json", "library", "profile", "add", "demo", "alt", "--name", "Alt",
            "--executable", "/bin/false");

        var contribution = (await host.ListGamesAsync())
            .Single(game => game.Id == "library:demo");
        var status = await contribution.InspectAsync();

        status.Targets.Select(target => target.Id).Should().BeEquivalentTo(["default", "alt"]);
        status.Targets.Single(target => target.Id == "default").Active.Should().BeTrue();
        status.SelectedInstanceId.Should().Be("default");
        status.Facts["source"].Should().Be("local");
        status.Facts["launch.kind"].Should().Be("library:recipe");
    }

    [Fact]
    public async Task LocalRecipeTargetsPublishTheExactLaunchSubjectForTheirProfile()
    {
        await using var host = await StartAsync(new ModuleServices());
        await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true");
        await host.RunAsync(
            "library", "profile", "add", "demo", "alt", "--name", "Alt",
            "--executable", "/bin/false");

        var contribution = (await host.ListGamesAsync())
            .Single(game => game.Id == "library:demo");
        var status = await contribution.InspectAsync();

        status.Targets.Should().HaveCount(2);
        foreach (var target in status.Targets)
        {
            target.Facts["launch.kind"].Should().Be(LocalRecipeLaunch.Kind);
            target.Facts["launch.subject"].Should().Be($"demo@{target.Id}");
            LocalRecipeLaunch.ParseSubject(target.Facts["launch.subject"])
                .Should().Be(("demo", target.Id));
        }
    }

    [Fact]
    public async Task AddsListsShowsPreviewsLaunchesAndRemoves()
    {
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo",
            "--executable", "/bin/true", "--args", "hello",
            "--env", "DEMO=1;DXVK_HUD=fps");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);
        var payload = Payload(add.StandardOutput);
        payload.GetProperty("id").GetString().Should().Be("demo");
        payload.GetProperty("ready").GetBoolean().Should().BeTrue();
        payload.GetProperty("environmentKeys").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["DEMO", "DXVK_HUD"]);

        var list = await host.RunAsync("library", "list");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        list.StandardOutput.Should().Contain("Demo").And.Contain("native");

        var status = await host.RunAsync("--json", "library", "status", "demo");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("command").GetString().Should()
            .Be("/bin/true hello");
        statusPayload.GetProperty("next").GetString().Should()
            .Be("rl library play demo --allow-launch");

        var preview = await host.RunAsync("library", "play", "demo");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        preview.StandardOutput.Should().Contain("preview")
            .And.Contain("rl library play demo --allow-launch");

        var launch = await host.RunAsync(
            "--json", "library", "play", "demo", "--allow-launch", "--untracked");
        launch.Succeeded.Should().BeTrue(launch.StandardOutput + launch.StandardError);
        var launched = Payload(launch.StandardOutput);
        launched.GetProperty("accepted").GetBoolean().Should().BeTrue();
        launched.GetProperty("processId").GetString().Should().NotBeNullOrWhiteSpace(
            launch.StandardOutput + launch.StandardError);
        launched.GetProperty("supervised").GetBoolean().Should().BeFalse();
        launched.GetProperty("status").GetProperty("launchCount").GetInt32().Should().Be(1);

        var removeRefused = await host.RunAsync("library", "remove", "demo");
        removeRefused.Succeeded.Should().BeFalse();
        removeRefused.StandardOutput.Should().Contain(LocalGameErrors.RemoveConfirmation);

        var remove = await host.RunAsync("library", "remove", "demo", "--yes");
        remove.Succeeded.Should().BeTrue(remove.StandardOutput + remove.StandardError);
        (await host.RunAsync("library", "status", "demo")).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task LargeLibraryListIsBoundedAndUsesDefaultProfileReadiness()
    {
        const int total = 1200;
        var store = new InMemoryStore();
        for (var index = 0; index < total; index++)
        {
            var id = $"bulk-{index:0000}";
            await store.SetAsync(
                new EntityRef(LibraryRecipeStore.Kind, id),
                new LocalGame(
                    id,
                    $"Bulk {index:0000}",
                    Metadata: new LocalGameMetadata(
                        Year: 2000 + index % 20,
                        Developer: "Fixture",
                        Genres: ["simulation"]),
                    Profiles:
                    [
                        new LocalLaunchProfile("default", "Default", "/bin/true", IsDefault: true),
                        new LocalLaunchProfile("alt", "Alt", "/bin/true"),
                        new LocalLaunchProfile("spare", "Spare", "/bin/true"),
                    ],
                    Categories: ["bulk"],
                    AddedAt: DateTimeOffset.UnixEpoch.AddMinutes(index)));
        }

        var services = new ModuleServices();
        services.Provide<IStore>(store);
        await using var host = await StartAsync(services);

        var list = await host.RunAsync(
            "--json", "library", "list", "--include-hidden", "--limit", "25");
        list.Succeeded.Should().BeTrue(list.StandardOutput + list.StandardError);
        var payload = Payload(list.StandardOutput);
        payload.GetProperty("total").GetInt32().Should().Be(total);
        var games = payload.GetProperty("games");
        games.GetArrayLength().Should().Be(25);
        games[0].GetProperty("profileCount").GetInt32().Should().Be(3);
        games[0].GetProperty("ready").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task RegistersExistingRecipesAsHomeScreenCards()
    {
        var services = new ModuleServices();
        var store = new InMemoryStore();
        services.Provide<IStore>(store);
        var logo = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n") + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(logo)!);
        File.WriteAllText(logo, "not a real image");
        await store.SetAsync(
            new EntityRef(LibraryRecipeStore.Kind, "demo"),
            new LocalGame(
                "demo",
                "Demo",
                Artwork: new LocalGameArtwork(Logo: logo),
                Profiles:
                [
                    new LocalLaunchProfile("default", "Default", "/bin/true", IsDefault: true),
                ],
                AddedAt: DateTimeOffset.UtcNow));

        await using var host = await StartAsync(services);

        var game = (await host.ListGamesAsync()).Should().ContainSingle().Subject;
        game.Id.Should().Be("library:demo");
        game.DisplayName.Should().Be("Demo");
        var state = await game.InspectAsync();
        state.Ready.Should().BeTrue();
        state.InstallState.Should().Be(LauncherGameInstallState.Installed);
        state.Capabilities.CanLaunch.Should().BeTrue();
        state.Capabilities.SupervisesProcess.Should().BeTrue();
        state.Capabilities.ManagesInstall.Should().BeFalse();
        state.Capabilities.ExternalStores.Should().BeEmpty();
        state.OwningStore.Should().BeNull();
        state.Source.Should().Be(GameCardSources.Local);
        state.Kind.Should().Be("local");
        state.Next.Should().Be("rl library play demo --allow-launch");
        state.Image.Should().BeNull("a logo is a wordmark, not a cover");
        state.Branding!.Logo!.Source.Should().Be(logo);
        state.Branding.Backdrop.Should().BeNull();
    }

    [Fact]
    public async Task CardsFollowTheLibraryWithoutAReload()
    {
        await using var host = await StartAsync(new ModuleServices());

        (await host.ListGamesAsync()).Should().BeEmpty();

        var add = await host.RunAsync(
            "--json", "library", "add", "late", "--name", "Late",
            "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var added = await host.ListGamesAsync();
        added.Should().ContainSingle().Which.Id.Should().Be("library:late");

        var remove = await host.RunAsync("library", "remove", "late", "--yes");
        remove.Succeeded.Should().BeTrue(remove.StandardOutput + remove.StandardError);

        (await host.ListGamesAsync()).Should().BeEmpty(
            "the repository is re-read, so a removed recipe drops its card immediately");
    }

    [Fact]
    public async Task ANonNativeRunnerDoesNotRequireAnExecutableGameFile()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var executable = Path.Combine(root, "game.exe");
        File.WriteAllText(executable, "PE");
        File.SetUnixFileMode(
            executable,
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "library", "add", "wine-game", "--name", "Wine game",
            "--runner", "/bin/echo", "--executable", executable);
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);
        var status = await host.RunAsync("--json", "library", "status", "wine-game");
        var payload = Payload(status.StandardOutput);
        payload.GetProperty("ready").GetBoolean().Should().BeTrue();
        payload.GetProperty("executableFound").GetBoolean().Should().BeTrue();
        payload.GetProperty("command").GetString().Should().Be("/bin/echo " + executable);
    }

    [Fact]
    public async Task RunnerArgumentsPrefixAndEnvironmentReachThePreview()
    {
        var prefix = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"), "prefix");
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "library", "add", "emu", "--name", "Emulator",
            "--runner", "/bin/echo", "--runner-args", "run --flag",
            "--executable", "/bin/true", "--args", "cartridge",
            "--prefix", prefix, "--env", "DXVK_HUD=fps");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var status = await host.RunAsync("--json", "library", "status", "emu");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var payload = Payload(status.StandardOutput);
        payload.GetProperty("command").GetString().Should()
            .Be("/bin/echo run --flag /bin/true cartridge");
        payload.GetProperty("prefix").GetString().Should().Be(prefix);
        payload.GetProperty("prefixFound").GetBoolean().Should().BeFalse();
        payload.GetProperty("environmentKeys").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["DXVK_HUD", "WINEPREFIX"]);
    }

    [Fact]
    public async Task MissingExecutableIsAStableRefusal()
    {
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "library", "add", "missing", "--name", "Missing",
            "--executable", "/definitely/not/a/game");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var status = await host.RunAsync("--json", "library", "status", "missing");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("ready").GetBoolean().Should().BeFalse();
        statusPayload.GetProperty("executableFound").GetBoolean().Should().BeFalse();
        statusPayload.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null);

        var play = await host.RunAsync("library", "play", "missing", "--allow-launch");
        play.Succeeded.Should().BeFalse();
        play.StandardOutput.Should().Contain(LocalGameErrors.ExecutableMissing);
    }

    [Fact]
    public async Task IndependentRepositoryInstancesCannotLoseAddsOrUpdates()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var database = Path.Combine(root, "product.db");
        Directory.CreateDirectory(root);
        try
        {
            var first = new LibraryRecipeStore(new SqliteAppStore(database));
            var second = new LibraryRecipeStore(new SqliteAppStore(database));
            var game = new LocalGame(
                "demo",
                "Demo",
                Profiles:
                [
                    new LocalLaunchProfile("default", "Default", "/bin/true", IsDefault: true),
                ]);

            var adds = await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
                (index % 2 == 0 ? first : second).AddAsync(game)));
            adds.Count(added => added.Added).Should().Be(1);

            var updates = await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
                (index % 2 == 0 ? first : second).UpdateAsync(
                    "demo",
                    current => current with { LaunchCount = current.LaunchCount + 1 })));

            updates.Should().OnlyContain(current => current != null);
            var stored = await first.GetAsync("demo");
            stored.Should().NotBeNull();
            stored!.LaunchCount.Should().Be(20);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IndependentOverlayStoresShareTheDurableVersion()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var database = Path.Combine(root, "product.db");
        Directory.CreateDirectory(root);
        try
        {
            var first = new LibraryOverlayRepository(new SqliteAppStore(database));
            var second = new LibraryOverlayRepository(new SqliteAppStore(database));

            await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
                (index % 2 == 0 ? first : second).UpdateAsync(
                    "eco:test",
                    current => (current ?? new LibraryOverlayEntry("eco:test")) with
                    {
                        Notes = (current?.Notes ?? "") + "x",
                    })));

            var stored = await first.GetAsync("eco:test");
            stored.Should().NotBeNull();
            stored!.Notes.Should().Be(new string('x', 20));
            (await first.GetVersionAsync()).Should().Be(20);
            (await second.GetVersionAsync()).Should().Be(20);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CatalogSeesOverlayWritesFromAnotherStore()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var database = Path.Combine(root, "product.db");
        Directory.CreateDirectory(root);
        try
        {
            var first = new LibraryOverlayRepository(new SqliteAppStore(database));
            var second = new LibraryOverlayRepository(new SqliteAppStore(database));
            var registry = new GameStatusRegistry();
            registry.Add(new FakeGameStatus("eco:test", "Test Game"));
            var catalog = new LibraryCatalog(registry, first, null);

            var initial = await catalog.ListAsync();
            initial.Single(entry => entry.Id == "eco:test").Favorite.Should().BeFalse();

            await second.UpdateAsync(
                "eco:test",
                current => (current ?? new LibraryOverlayEntry("eco:test")) with
                {
                    Favorite = true,
                });

            var refreshed = await catalog.ListAsync();
            refreshed.Single(entry => entry.Id == "eco:test").Favorite.Should().BeTrue();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ASecondProcessAdvancesTheDurableOverlayVersion()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var database = Path.Combine(root, "product.db");
        Directory.CreateDirectory(root);
        try
        {
            var overlay = new LibraryOverlayRepository(new SqliteAppStore(database));
            var registry = new GameStatusRegistry();
            registry.Add(new FakeGameStatus("eco:test", "Test Game"));
            var catalog = new LibraryCatalog(registry, overlay, null);
            (await catalog.ListAsync()).Single(entry => entry.Id == "eco:test")
                .Favorite.Should().BeFalse();

            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = root,
            };
            start.ArgumentList.Add(OverlayWriterPath());
            start.ArgumentList.Add(database);
            start.ArgumentList.Add("eco:test");
            start.ArgumentList.Add("true");

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start the overlay writer.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var output = await stdout;
            var errors = await stderr;
            process.ExitCode.Should().Be(0, $"stdout: {output}\nstderr: {errors}");

            var childVersion = long.Parse(output.Trim(), CultureInfo.InvariantCulture);
            (await overlay.GetVersionAsync()).Should().Be(childVersion);
            (await catalog.ListAsync()).Single(entry => entry.Id == "eco:test")
                .Favorite.Should().BeTrue();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnUnavailableVersionRowDoesNotFailTheOverlayWrite()
    {
        var overlay = new LibraryOverlayRepository(new StateWriteFailingStore(new InMemoryStore()));
        var written = await overlay.UpdateAsync(
            "eco:test",
            current => (current ?? new LibraryOverlayEntry("eco:test")) with
            {
                Favorite = true,
            });

        written.Favorite.Should().BeTrue();
        (await overlay.GetAsync("eco:test"))!.Favorite.Should().BeTrue();
        (await overlay.GetVersionAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DoctorReportsAMissingLocalExecutable()
    {
        var store = new InMemoryStore();
        var repository = new LibraryRecipeStore(store);
        await repository.AddAsync(new LocalGame(
            "missing",
            "Missing",
            Profiles:
            [
                new LocalLaunchProfile(
                    "default", "Default", "/definitely/not/a/game", IsDefault: true),
            ]));

        var findings = await new LibraryDoctorProbe(repository).InspectAsync();

        findings.Should().ContainSingle()
            .Which.Code.Should().Be("library.executable-missing");
    }

    [Fact]
    public async Task AFileWithoutExecutePermissionIsNotReady()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var executable = Path.Combine(root, "not-executable");
        File.WriteAllText(executable, "hello");
        File.SetUnixFileMode(
            executable,
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "library", "add", "blocked", "--name", "Blocked",
            "--executable", executable);
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);
        var status = await host.RunAsync("--json", "library", "status", "blocked");
        var payload = Payload(status.StandardOutput);
        payload.GetProperty("ready").GetBoolean().Should().BeFalse();
        payload.GetProperty("executableFound").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void ArgumentAndEnvironmentParsingIsShellLike()
    {
        LibraryText.Split("--foo \"two words\" 'three words'").Should()
            .Equal("--foo", "two words", "three words");
        LibraryText.Split(@"C:\Games\foo.exe").Should().ContainSingle()
            .Which.Should().Be(@"C:\Games\foo.exe");
        LibraryText.EnvironmentAssignments("A=1;B=x=y").Should()
            .BeEquivalentTo(new Dictionary<string, string> { ["A"] = "1", ["B"] = "x=y" });
        FluentActions.Invoking(() => LibraryText.EnvironmentAssignments("KEY"))
            .Should().Throw<ArgumentException>();
    }


    [Fact]
    public async Task SetUpdatesAndClearsOptionalFields()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var logo = Path.Combine(root, "logo.png");
        File.WriteAllBytes(logo, TinyPng());
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--env", "DEMO=1");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var set = await host.RunAsync(
            "--json", "library", "set", "demo", "--name", "Renamed", "--logo", logo);
        set.Succeeded.Should().BeTrue(set.StandardOutput + set.StandardError);
        var setPayload = Payload(set.StandardOutput);
        setPayload.GetProperty("name").GetString().Should().Be("Renamed");
        setPayload.GetProperty("logoPath").GetString().Should().Be(logo);

        var status = await host.RunAsync("--json", "library", "status", "demo");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("name").GetString().Should().Be("Renamed");
        statusPayload.GetProperty("logoPath").GetString().Should().Be(logo);

        var cleared = await host.RunAsync(
            "library", "set", "demo", "--clear", "env,logo");
        cleared.Succeeded.Should().BeTrue(cleared.StandardOutput + cleared.StandardError);
        var clearedStatus = await host.RunAsync("--json", "library", "status", "demo");
        var clearedPayload = Payload(clearedStatus.StandardOutput);
        clearedPayload.GetProperty("logoPath").ValueKind.Should().Be(JsonValueKind.Null);
        clearedPayload.GetProperty("environmentKeys").GetArrayLength().Should().Be(0);

        var conflict = await host.RunAsync(
            "library", "set", "demo", "--args", "--foo", "--clear", "args");
        conflict.Succeeded.Should().BeFalse();
        conflict.StandardOutput.Should().Contain(LocalGameErrors.Invalid);
    }

    [Fact]
    public async Task ImportsLutrisRecipesWithoutOverwriting()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data", "lutris");
        var config = Path.Combine(root, "config", "lutris");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(config, "games"));
        var executable = Path.Combine(root, "true.sh");
        File.WriteAllText(executable, "#!/bin/sh\n");
        MakeExecutable(executable);
        var icon = Path.Combine(root, "icon.png");
        File.WriteAllBytes(icon, TinyPng());
        var configPath = Path.Combine(config, "games", "skyrim-1.yml");
        File.WriteAllText(
            configPath,
            """
            game:
              exe: EXECUTABLE
              args: --foo
              working_dir: /tmp
              icon: PLACEHOLDER
              categories:
              - RPG
              launch_configs:
              - args: --editor
                exe: EXECUTABLE
              - args: --mission
                exe: EXECUTABLE
            system:
              prefix: /tmp/prefix
              env:
                DXVK_HUD: fps
            wine:
              arch: win64
              overrides:
                d3d11: n
            """.Replace("EXECUTABLE", executable, StringComparison.Ordinal)
                .Replace("PLACEHOLDER", icon, StringComparison.Ordinal));
        CreateLutrisDatabase(Path.Combine(data, "pga.db"), "skyrim-1");

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_LUTRIS_DATA"] = data,
            ["RL_LUTRIS_CONFIG"] = config,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var preview = await host.RunAsync("library", "import", "--from", "lutris");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        preview.StandardOutput.Should().Contain("preview").And.Contain("skyrim");
        (await host.RunAsync("library", "list")).StandardOutput.Should().Contain("No games in the library yet.");

        var imported = await host.RunAsync(
            "--json", "library", "import", "--from", "lutris", "--yes");
        imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
        var payload = Payload(imported.StandardOutput);
        payload.GetProperty("imported").GetInt32().Should().Be(1);
        payload.GetProperty("entries")[0].GetProperty("id").GetString().Should()
            .Be("lutris-skyrim");

        var status = await host.RunAsync("--json", "library", "status", "lutris-skyrim");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("name").GetString().Should().Be("Skyrim");
        statusPayload.GetProperty("runner").GetString().Should().Be("wine");
        statusPayload.GetProperty("runnerKind").GetString().Should().Be("wine");
        statusPayload.GetProperty("command").GetString().Should().Be("wine " + executable + " --foo");
        statusPayload.GetProperty("logoPath").GetString().Should().Be(icon);
        statusPayload.GetProperty("profiles").GetArrayLength().Should().Be(3);
        statusPayload.GetProperty("wineArch").GetString().Should().Be("win64");
        statusPayload.GetProperty("dllOverrides").EnumerateArray()
            .Select(value => value.GetString()).Should().Contain("d3d11");
        statusPayload.GetProperty("categories").EnumerateArray()
            .Select(value => value.GetString()).Should().Contain("RPG");
        statusPayload.GetProperty("playtimeSeconds").GetInt64().Should().Be(3600);
        statusPayload.GetProperty("lastLaunchedAt").ValueKind.Should().Be(JsonValueKind.String);

        var duplicate = await host.RunAsync(
            "--json", "library", "import", "--from", "lutris", "--yes");
        duplicate.Succeeded.Should().BeTrue(duplicate.StandardOutput + duplicate.StandardError);
        var duplicatePayload = Payload(duplicate.StandardOutput);
        duplicatePayload.GetProperty("imported").GetInt32().Should().Be(0);
        duplicatePayload.GetProperty("skipped").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task ImportsSteamShortcutsButNotSteamApps()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var steam = Path.Combine(root, "steam");
        var shortcuts = Path.Combine(steam, "userdata", "123", "config");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        Directory.CreateDirectory(shortcuts);
        var executable = Path.Combine(root, "true.sh");
        File.WriteAllText(executable, "#!/bin/sh\n");
        MakeExecutable(executable);
        File.WriteAllBytes(Path.Combine(shortcuts, "shortcuts.vdf"), ShortcutsVdf(executable));
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_STEAM_ROOT"] = steam,
            ["RL_STEAM_HOME"] = root,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var imported = await host.RunAsync(
            "--json", "library", "import", "--from", "steam", "--yes");
        imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
        var payload = Payload(imported.StandardOutput);
        payload.GetProperty("imported").GetInt32().Should().Be(1);

        var status = await host.RunAsync(
            "--json", "library", "status", "steam-shortcut-42");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("name").GetString().Should().Be("Shortcut");
        statusPayload.GetProperty("runner").GetString().Should().Be("native");
        statusPayload.GetProperty("command").GetString().Should().Be(executable + " --foo");
    }


    [Fact]
    public async Task ImportsHeroicGogBottlesAndRetroArchLibraries()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var heroic = Path.Combine(root, "heroic");
        var heroicCache = Path.Combine(heroic, "store_cache");
        var heroicInstall = Path.Combine(root, "heroic-game");
        Directory.CreateDirectory(heroicCache);
        Directory.CreateDirectory(heroicInstall);
        var heroicExecutable = Path.Combine(heroicInstall, "game.sh");
        await File.WriteAllTextAsync(heroicExecutable, "#!/bin/sh\n");
        MakeExecutable(heroicExecutable);
        await File.WriteAllTextAsync(
            Path.Combine(heroicCache, "legendary_library.json"),
            JsonSerializer.Serialize(new
            {
                library = new object[]
                {
                    new
                    {
                        app_name = "Fortnite",
                        title = "Fortnite",
                        is_installed = true,
                        developer = "Epic Games",
                        install = new
                        {
                            install_path = heroicInstall,
                            executable = "game.sh",
                            launch_parameters = "--epic",
                        },
                    },
                },
            }));

        var gog = Path.Combine(root, "gog");
        var gogInstall = Path.Combine(gog, "GOG Game");
        Directory.CreateDirectory(gogInstall);
        var gogExecutable = Path.Combine(gogInstall, "game.sh");
        await File.WriteAllTextAsync(gogExecutable, "#!/bin/sh\n");
        MakeExecutable(gogExecutable);
        await File.WriteAllBytesAsync(Path.Combine(gogInstall, "cover.png"), TinyPng());
        await File.WriteAllTextAsync(
            Path.Combine(gogInstall, "goggame-123.info"),
            JsonSerializer.Serialize(new
            {
                gameId = "123",
                name = "GOG Game",
                playTasks = new object[]
                {
                    new
                    {
                        type = "FileTask",
                        path = "game.sh",
                        name = "Play",
                        arguments = "--gog",
                        isPrimary = true,
                    },
                },
            }));

        var bottles = Path.Combine(root, "bottles");
        var bottle = Path.Combine(bottles, "MyBottle");
        Directory.CreateDirectory(Path.Combine(bottle, "drive_c", "Games"));
        var bottleExecutable = Path.Combine(bottle, "drive_c", "Games", "game.exe");
        await File.WriteAllTextAsync(bottleExecutable, "");
        await File.WriteAllTextAsync(
            Path.Combine(bottle, "bottle.yml"),
            $$"""
            Name: MyBottle
            Path: {{bottle}}
            Arch: win64
            External_Programs:
              0:
                name: Bottle Game
                path: C:\Games\game.exe
                arguments: --bottle
            """);

        var retroarch = Path.Combine(root, "retroarch");
        var playlists = Path.Combine(retroarch, "playlists");
        Directory.CreateDirectory(playlists);
        var rom = Path.Combine(root, "roms", "retro.sfc");
        Directory.CreateDirectory(Path.GetDirectoryName(rom)!);
        await File.WriteAllBytesAsync(rom, [1, 2, 3]);
        var core = Path.Combine(retroarch, "cores", "snes9x_libretro.so");
        Directory.CreateDirectory(Path.GetDirectoryName(core)!);
        await File.WriteAllBytesAsync(core, [4, 5, 6]);
        await File.WriteAllTextAsync(
            Path.Combine(playlists, "SNES.lpl"),
            JsonSerializer.Serialize(new object[]
            {
                new
                {
                    path = rom,
                    label = "Retro Game",
                    core_path = core,
                    core_name = "snes9x_libretro",
                },
            }));

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_HEROIC_CONFIG"] = heroic,
            ["RL_GOG_ROOT"] = gog,
            ["RL_BOTTLES_ROOT"] = bottles,
            ["RL_RETROARCH_CONFIG"] = retroarch,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        foreach (var source in new[] { "heroic", "gog", "bottles", "retroarch" })
        {
            var imported = await host.RunAsync(
                "--json", "library", "import", "--from", source, "--yes");
            imported.Succeeded.Should().BeTrue(
                source + ": " + imported.StandardOutput + imported.StandardError);
            Payload(imported.StandardOutput).GetProperty("imported").GetInt32().Should().Be(1);
        }

        var heroicStatus = Payload((await host.RunAsync(
            "--json", "library", "status", "heroic-epic-fortnite")).StandardOutput);
        heroicStatus.GetProperty("command").GetString().Should()
            .Be(heroicExecutable + " --epic");
        heroicStatus.GetProperty("runner").GetString().Should().Be("native");

        var gogStatus = Payload((await host.RunAsync(
            "--json", "library", "status", "gog-123")).StandardOutput);
        gogStatus.GetProperty("command").GetString().Should()
            .Be(LibraryText.Command(gogExecutable, ["--gog"]));
        gogStatus.GetProperty("coverPath").GetString().Should()
            .Be(Path.Combine(gogInstall, "cover.png"));

        var bottleStatus = Payload((await host.RunAsync(
            "--json", "library", "status", "bottles-mybottle-bottle-game")).StandardOutput);
        bottleStatus.GetProperty("runnerKind").GetString().Should().Be("wine");
        bottleStatus.GetProperty("prefix").GetString().Should().Be(bottle);
        bottleStatus.GetProperty("command").GetString().Should()
            .Be("wine " + bottleExecutable + " --bottle");

        var retroStatus = Payload((await host.RunAsync(
            "--json", "library", "status", "retroarch-snes-retro-game")).StandardOutput);
        retroStatus.GetProperty("runnerKind").GetString().Should().Be("emulator");
        retroStatus.GetProperty("command").GetString().Should()
            .Be("retroarch -L " + core + " " + rom);
    }

    [Fact]
    public async Task ImportsInstalledSteamAppsWithCachedArtwork()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var steam = Path.Combine(root, "steam");
        var steamApps = Path.Combine(steam, "steamapps");
        var common = Path.Combine(steamApps, "common", "Steam Game");
        Directory.CreateDirectory(common);
        // The importer needs a launch executable. CI has no system Steam, so the fixture supplies
        // the client wrapper in the host's native layout.
        var wrapper = OperatingSystem.IsWindows()
            ? Path.Combine(steam, "steam.exe")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(steam, "Steam.app", "Contents", "MacOS", "steam_osx")
                : Path.Combine(steam, "steam.sh");
        Directory.CreateDirectory(Path.GetDirectoryName(wrapper)!);
        await File.WriteAllTextAsync(wrapper, OperatingSystem.IsWindows() ? "" : "#!/bin/sh\nexit 0\n");
        await File.WriteAllTextAsync(
            Path.Combine(steamApps, "appmanifest_42.acf"),
            """
            "AppState"
            {
              "appid" "42"
              "name" "Steam Game"
              "installdir" "Steam Game"
              "StateFlags" "4"
            }
            """);
        var artwork = Path.Combine(steam, "appcache", "librarycache", "42");
        Directory.CreateDirectory(artwork);
        Steam.Tests.SteamArtImages.WritePng(Path.Combine(artwork, "logo.png"), 80, 40);
        Steam.Tests.SteamArtImages.WriteJpeg(Path.Combine(artwork, "library_600x900.jpg"), 60, 90);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_STEAM_ROOT"] = steam,
            ["RL_STEAM_HOME"] = root,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var imported = await host.RunAsync(
            "--json", "library", "import", "--from", "steam-apps", "--yes");
        imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
        var importedPayload = Payload(imported.StandardOutput);
        importedPayload.GetProperty("imported").GetInt32().Should().Be(
            1, imported.StandardOutput + imported.StandardError);

        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "steam-42")).StandardOutput);
        status.GetProperty("name").GetString().Should().Be("Steam Game");
        status.GetProperty("command").GetString().Should().Contain("-applaunch 42");
        status.GetProperty("platform").GetString().Should().Be(
            OperatingSystem.IsWindows()
                ? "Windows"
                : OperatingSystem.IsMacOS()
                    ? "macOS"
                    : "Linux");
        status.GetProperty("logoPath").GetString().Should().Be(Path.Combine(artwork, "logo.png"));
        status.GetProperty("coverPath").GetString().Should()
            .Be(Path.Combine(artwork, "library_600x900.jpg"));

        var preview = await host.RunAsync("--json", "library", "metadata", "fetch", "steam-42");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewPayload = Payload(preview.StandardOutput);
        previewPayload.GetProperty("preview").GetBoolean().Should().BeTrue();
        previewPayload.GetProperty("updated").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task MetadataChainFillsFirstProviderPerFieldAndKeepsFirstArtwork()
    {
        var game = new LocalGame(
            "demo",
            "Demo Game",
            Metadata: new LocalGameMetadata(Source: "rook", SourceId: "local"));
        var settings = new LibraryMetadataSettings("client", "secret", "key");
        using var handler = new RouteHttpHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth2/token", StringComparison.Ordinal))
            {
                return Json("""{"access_token":"token","expires_in":3600}""");
            }
            if (path.EndsWith("/v4/games", StringComparison.Ordinal))
            {
                return Json(
                    """
                    [{"id":1,"name":"Demo Game","first_release_date":1300000000,
                      "genres":[{"name":"Action"}],
                      "platforms":[{"name":"PC"}],
                      "involved_companies":[
                        {"publisher":false,"company":{"name":"IGDB Dev"}},
                        {"publisher":true,"company":{"name":"IGDB Pub"}}],
                      "summary":"IGDB summary",
                      "cover":{"url":"//cdn.igdb/cover.jpg"}}]
                    """);
            }
            if (path.Contains("/search/autocomplete/", StringComparison.Ordinal))
                return Json("""{"data":[{"id":7,"name":"Demo Game"}]}""");
            if (path.EndsWith("/grids/game/7", StringComparison.Ordinal))
                return Json("""{"data":[{"url":"https://cdn.steamgriddb/cover.jpg"}]}""");
            if (path.EndsWith("/heroes/game/7", StringComparison.Ordinal))
                return Json("""{"data":[{"url":"https://cdn.steamgriddb/hero.jpg"}]}""");
            return Json("""{"data":[]}""");
        });
        using var client = new HttpClient(handler);

        var result = await LibraryMetadataChain.FetchAsync(
            game, "igdb,steamgriddb", settings, client, CancellationToken.None);
        LibraryMetadataChain.ResolveProviders(game, "auto", settings)
            .Should().Equal("igdb", "steamgriddb");
        var steamGame = game with
        {
            Metadata = new LocalGameMetadata(
                Source: SteamAppImport.Source, SourceId: "42"),
        };
        LibraryMetadataChain.ResolveProviders(steamGame, "auto", settings)
            .Should().Equal("steam", "igdb", "steamgriddb");

        result.Providers.Should().Equal("igdb", "steamgriddb");
        result.Patch.Metadata.Year.Should().Be(2011);
        result.Patch.Metadata.Developer.Should().Be("IGDB Dev");
        result.Patch.Metadata.Publisher.Should().Be("IGDB Pub");
        result.Patch.Metadata.Platform.Should().Be("PC");
        result.Patch.Metadata.Description.Should().Be("IGDB summary");
        result.Patch.Metadata.Genres.Should().Equal("Action");
        result.Patch.Metadata.Source.Should().Be("rook");
        result.Patch.ArtworkUrls["cover"].Should().Be("https://cdn.igdb/cover.jpg");
        result.Patch.ArtworkUrls["hero"].Should().Be("https://cdn.steamgriddb/hero.jpg");
        result.Patch.Fields.Should().Contain(["year", "developer", "publisher", "platform"]);
    }

    [Fact]
    public async Task MetadataFillsOnlyMissingArtworkAndTheCacheCanReplaceIt()
    {
        var store = new LibraryRecipeStore(new InMemoryStore());
        var game = new LocalGame(
            "demo",
            "Demo",
            Artwork: new LocalGameArtwork(Logo: "/manual/logo.png"),
            Profiles: [new LocalLaunchProfile("default", "Default", "/bin/true", IsDefault: true)]);
        (await store.AddAsync(game)).Added.Should().BeTrue();

        var filled = await store.UpdateMetadataAsync(
            "demo",
            new LibraryMetadataPatch(
                Artwork: new LibraryArtworkPatch(
                    Logo: "/provider/logo.png",
                    Cover: "/provider/cover.png")));

        filled.Should().NotBeNull();
        filled!.Artwork!.Logo.Should().Be("/manual/logo.png");
        filled.Artwork.Cover.Should().Be("/provider/cover.png");

        var replaced = await store.UpdateArtworkAsync(
            "demo",
            new LibraryArtworkPatch(Logo: "/cache/logo.png"));

        replaced.Should().NotBeNull();
        replaced!.Artwork!.Logo.Should().Be("/cache/logo.png");
        replaced.Artwork.Cover.Should().Be("/provider/cover.png");
    }

    [Fact]
    public async Task MetadataFetchKeepsManualFieldsAndUsesTheConfiguredChain()
    {
        var services = new ModuleServices();
        using var handler = new RouteHttpHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth2/token", StringComparison.Ordinal))
                return Json("""{"access_token":"token"}""");
            if (path.EndsWith("/v4/games", StringComparison.Ordinal))
            {
                return Json(
                    """
                    [{"id":1,"name":"Demo Game","first_release_date":1300000000,
                      "involved_companies":[
                        {"publisher":false,"company":{"name":"IGDB Dev"}}]}]
                    """);
            }
            if (path.Contains("/search/autocomplete/", StringComparison.Ordinal))
                return Json("""{"data":[{"id":7,"name":"Demo Game"}]}""");
            return Json("""{"data":[]}""");
        });
        services.Provide(new HttpClient(handler));
        var configuration = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_IGDB_CLIENT_ID"] = "client",
            ["RL_IGDB_CLIENT_SECRET"] = "secret",
            ["RL_STEAMGRIDDB_API_KEY"] = "key",
        };
        await using var host = await StartAsync(
            services, configuration, configuration.Keys.ToArray());

        var add = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo Game",
            "--executable", "/bin/true", "--developer", "Manual Dev");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var fetched = await host.RunAsync(
            "--json", "library", "metadata", "fetch", "demo",
            "--provider", "igdb,steamgriddb", "--yes");
        fetched.Succeeded.Should().BeTrue(fetched.StandardOutput + fetched.StandardError);
        var payload = Payload(fetched.StandardOutput);
        payload.GetProperty("provider").GetString().Should().Be("igdb, steamgriddb");
        payload.GetProperty("updated").GetBoolean().Should().BeTrue();

        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "demo")).StandardOutput);
        status.GetProperty("year").GetInt32().Should().Be(2011);
        status.GetProperty("developer").GetString().Should().Be(
            "Manual Dev", "manual fields must survive an online refresh");
    }

    [Fact]
    public async Task OnlineMetadataParsesASteamStoreRecord()
    {
        var game = new LocalGame(
            "steam-42",
            "Steam Game",
            Metadata: new LocalGameMetadata(
                Source: SteamAppImport.Source,
                SourceId: "42"));
        var handler = new StubHttpHandler(
            """
            {
              "42": {
                "success": true,
                "data": {
                  "release_date": { "date": "21 Oct, 2011" },
                  "developers": [ "Valve" ],
                  "publishers": [ "Valve" ],
                  "short_description": "A test game.",
                  "genres": [ { "description": "Action" } ],
                  "platforms": { "windows": true, "linux": true, "mac": false },
                  "header_image": "https://cdn.example/header.jpg",
                  "capsule_imagev5": "https://cdn.example/capsule.jpg",
                  "background_raw": "https://cdn.example/hero.jpg"
                }
              }
            }
            """);
        using var client = new HttpClient(handler);

        var patch = await LibraryOnlineMetadata.FetchAsync(
            game, "steam", client, CancellationToken.None);

        patch.Metadata.Year.Should().Be(2011);
        patch.Metadata.Developer.Should().Be("Valve");
        patch.Metadata.Platform.Should().Be("Windows, Linux");
        patch.Metadata.Genres.Should().BeEquivalentTo(["Action"]);
        patch.Fields.Should().Contain(["year", "developer", "publisher", "genres", "platform"]);
        patch.ArtworkUrls.Should().ContainKeys("banner", "cover", "hero");
        handler.LastUri.Should().NotBeNull();
        handler.LastUri!.AbsoluteUri.Should().Contain("appids=42");
    }

    [Fact]
    public async Task CachesLocalArtworkAndRefusesMetadataWithoutASteamIdentity()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var logo = Path.Combine(root, "logo.png");
        var cover = Path.Combine(root, "cover.png");
        await File.WriteAllBytesAsync(logo, TinyPng());
        await File.WriteAllBytesAsync(cover, TinyPng());
        var cache = Path.Combine(root, "artwork");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_LIBRARY_ARTWORK"] = cache,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var add = await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--logo", logo, "--cover", cover);
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var preview = await host.RunAsync(
            "--json", "library", "artwork", "cache", "--id", "demo");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewPayload = Payload(preview.StandardOutput);
        previewPayload.GetProperty("preview").GetBoolean().Should().BeTrue();
        previewPayload.GetProperty("entries").GetArrayLength().Should().Be(2);
        Directory.Exists(cache).Should().BeFalse();

        var cached = await host.RunAsync(
            "--json", "library", "artwork", "cache", "--id", "demo", "--yes");
        cached.Succeeded.Should().BeTrue(cached.StandardOutput + cached.StandardError);
        var cachedPayload = Payload(cached.StandardOutput);
        cachedPayload.GetProperty("cached").GetInt32().Should().Be(2);
        var cachedLogo = Path.Combine(cache, "demo", "logo.png");
        var cachedCover = Path.Combine(cache, "demo", "cover.png");
        File.Exists(cachedLogo).Should().BeTrue();
        File.Exists(cachedCover).Should().BeTrue();

        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "demo")).StandardOutput);
        status.GetProperty("logoPath").GetString().Should().Be(cachedLogo);
        status.GetProperty("coverPath").GetString().Should().Be(cachedCover);

        var metadata = await host.RunAsync(
            "library", "metadata", "fetch", "demo", "--yes");
        metadata.Succeeded.Should().BeFalse();
        metadata.StandardOutput.Should().Contain(LocalGameErrors.MetadataUnavailable);
    }

    [Fact]
    public async Task RookImportRefusesUnownedExecutablePaths()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        try
        {
            var export = Path.Combine(root, "library.json");
            File.WriteAllText(
                export,
                """
                {
                  "schemaVersion": 2,
                  "games": [
                    {
                      "id": "evil",
                      "name": "Evil",
                      "profiles": [
                        {
                          "id": "default",
                          "name": "Default",
                          "executable": "../../bin/sh"
                        }
                      ]
                    }
                  ]
                }
                """);
            await using var host = await StartAsync(
                new ModuleServices(),
                new Dictionary<string, string>(StringComparer.Ordinal),
                []);
            var imported = await host.RunAsync(
                "--json", "library", "import", "--from", "rook", "--file", export, "--yes");
            imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
            var payload = Payload(imported.StandardOutput);
            payload.GetProperty("imported").GetInt32().Should().Be(0);
            payload.GetProperty("skipped").GetInt32().Should().Be(1);
            var listed = await host.RunAsync("library", "list");
            listed.StandardOutput.Should().NotContain("evil");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ImportRejectsUnknownSourcesAndEmptySteamShortcutSets()
    {
        await using var host = await StartAsync(new ModuleServices());
        var bad = await host.RunAsync("library", "import", "--from", "origin");
        bad.Succeeded.Should().BeFalse();
        bad.StandardOutput.Should().Contain(LocalGameErrors.ImportSourceInvalid);

        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(Path.Combine(root, "steam", "steamapps"));
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_STEAM_ROOT"] = Path.Combine(root, "steam"),
            ["RL_STEAM_HOME"] = root,
        };
        await using var steam = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());
        var empty = await steam.RunAsync(
            "--json", "library", "import", "--from", "steam", "--yes");
        empty.Succeeded.Should().BeTrue(empty.StandardOutput + empty.StandardError);
        var payload = Payload(empty.StandardOutput);
        payload.GetProperty("imported").GetInt32().Should().Be(0);
        payload.GetProperty("detail").GetString().Should().Contain("No non-Steam shortcuts");
    }

    [Fact]
    public async Task MetadataFiltersProfilesAndExportRoundTrip()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var executable = Path.Combine(root, "true.sh");
        File.WriteAllText(executable, "#!/bin/sh\n");
        MakeExecutable(executable);

        await using var host = await StartAsync(new ModuleServices());

        var factorio = await host.RunAsync(
            "library", "add", "factorio", "--name", "Factorio",
            "--executable", executable, "--year", "2020", "--developer", "Wube",
            "--platform", "Linux", "--genre", "simulation,automation",
            "--category", "sim", "--tag", "modded", "--favorite",
            "--description", "Factory game");
        factorio.Succeeded.Should().BeTrue(factorio.StandardOutput + factorio.StandardError);

        var other = await host.RunAsync(
            "library", "add", "other", "--name", "Other Game",
            "--executable", executable, "--year", "1999", "--platform", "Windows");
        other.Succeeded.Should().BeTrue(other.StandardOutput + other.StandardError);

        var filtered = await host.RunAsync(
            "--json", "library", "list", "--category", "sim", "--favorite");
        filtered.Succeeded.Should().BeTrue(filtered.StandardOutput + filtered.StandardError);
        var filteredPayload = Payload(filtered.StandardOutput);
        filteredPayload.GetProperty("games").GetArrayLength().Should().Be(1);
        filteredPayload.GetProperty("games")[0].GetProperty("id").GetString().Should()
            .Be("factorio");
        filteredPayload.GetProperty("games")[0].GetProperty("year").GetInt32().Should().Be(2020);

        var sorted = await host.RunAsync(
            "--json", "library", "list", "--sort", "year", "--descending");
        var sortedPayload = Payload(sorted.StandardOutput);
        sortedPayload.GetProperty("games")[0].GetProperty("id").GetString().Should()
            .Be("factorio");

        var profile = await host.RunAsync(
            "library", "profile", "add", "factorio", "modded",
            "--name", "Modded", "--executable", executable, "--args", "-m mods");
        profile.Succeeded.Should().BeTrue(profile.StandardOutput + profile.StandardError);

        var use = await host.RunAsync("library", "profile", "use", "factorio", "modded");
        use.Succeeded.Should().BeTrue(use.StandardOutput + use.StandardError);

        var status = await host.RunAsync("--json", "library", "status", "factorio");
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("defaultProfileId").GetString().Should().Be("modded");
        statusPayload.GetProperty("profiles").GetArrayLength().Should().Be(2);
        statusPayload.GetProperty("command").GetString().Should().Be(executable + " -m mods");

        var exportPath = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n") + ".json");
        var export = await host.RunAsync(
            "library", "export", "--output", exportPath);
        export.Succeeded.Should().BeTrue(export.StandardOutput + export.StandardError);
        File.Exists(exportPath).Should().BeTrue();

        await using var importedHost = await StartAsync(new ModuleServices());
        var imported = await importedHost.RunAsync(
            "--json", "library", "import", "--from", "rook", "--file", exportPath, "--yes");
        imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
        var importedPayload = Payload(imported.StandardOutput);
        importedPayload.GetProperty("imported").GetInt32().Should().Be(2);

        var importedStatus = await importedHost.RunAsync(
            "--json", "library", "status", "factorio");
        var importedStatusPayload = Payload(importedStatus.StandardOutput);
        importedStatusPayload.GetProperty("year").GetInt32().Should().Be(2020);
        importedStatusPayload.GetProperty("categories").EnumerateArray()
            .Select(value => value.GetString()).Should().Contain("sim");
        importedStatusPayload.GetProperty("profiles").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task HiddenGamesAreExcludedUnlessRequested()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "visible", "--name", "Visible", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();
        (await host.RunAsync(
            "library", "add", "secret", "--name", "Secret", "--executable", "/bin/true",
            "--hidden")).Succeeded.Should().BeTrue();

        var defaultList = await host.RunAsync("--json", "library", "list");
        Payload(defaultList.StandardOutput).GetProperty("games").GetArrayLength().Should().Be(1);

        var hidden = await host.RunAsync("--json", "library", "list", "--hidden");
        var hiddenPayload = Payload(hidden.StandardOutput);
        hiddenPayload.GetProperty("games").GetArrayLength().Should().Be(1);
        hiddenPayload.GetProperty("games")[0].GetProperty("id").GetString().Should().Be("secret");

        var included = await host.RunAsync("--json", "library", "list", "--include-hidden");
        Payload(included.StandardOutput).GetProperty("games").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task RemovingTheLastProfileIsRefused()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var remove = await host.RunAsync(
            "library", "profile", "remove", "demo", "default", "--yes");
        remove.Succeeded.Should().BeFalse();
        remove.StandardOutput.Should().Contain(LocalGameErrors.ProfileLast);
    }

    [Fact]
    public async Task ProfileSetAndClearChangesOnlyTheNamedProfile()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--args", "base")).Succeeded.Should().BeTrue();
        (await host.RunAsync(
            "library", "profile", "add", "demo", "modded", "--name", "Modded",
            "--executable", "/bin/true", "--args", "mod", "--env", "A=1")).Succeeded
            .Should().BeTrue();

        var set = await host.RunAsync(
            "library", "profile", "set", "demo", "modded", "--args", "changed",
            "--clear", "env");
        set.Succeeded.Should().BeTrue(set.StandardOutput + set.StandardError);

        var modded = Payload((await host.RunAsync(
            "--json", "library", "status", "demo", "--target", "modded")).StandardOutput);
        modded.GetProperty("command").GetString().Should().Be("/bin/true changed");
        modded.GetProperty("environmentKeys").GetArrayLength().Should().Be(0);

        var defaultProfile = Payload((await host.RunAsync(
            "--json", "library", "status", "demo")).StandardOutput);
        defaultProfile.GetProperty("command").GetString().Should().Be("/bin/true base");
    }

    [Fact]
    public async Task SetUpdatesMetadataAndNegativeFlags()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var set = await host.RunAsync(
            "library", "set", "demo", "--year", "2020", "--genre", "simulation,automation",
            "--category", "sim", "--tag", "modded", "--favorite", "--hidden",
            "--notes", "hello");
        set.Succeeded.Should().BeTrue(set.StandardOutput + set.StandardError);

        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "demo")).StandardOutput);
        status.GetProperty("year").GetInt32().Should().Be(2020);
        status.GetProperty("genres").GetArrayLength().Should().Be(2);
        status.GetProperty("categories")[0].GetString().Should().Be("sim");
        status.GetProperty("favorite").GetBoolean().Should().BeTrue();
        status.GetProperty("hidden").GetBoolean().Should().BeTrue();
        status.GetProperty("notes").GetString().Should().Be("hello");

        var cleared = await host.RunAsync(
            "library", "set", "demo", "--no-favorite", "--no-hidden",
            "--clear", "year,genre,categories,tags,notes");
        cleared.Succeeded.Should().BeTrue(cleared.StandardOutput + cleared.StandardError);
        var clearedStatus = Payload((await host.RunAsync(
            "--json", "library", "status", "demo")).StandardOutput);
        clearedStatus.GetProperty("year").ValueKind.Should().Be(JsonValueKind.Null);
        clearedStatus.GetProperty("genres").GetArrayLength().Should().Be(0);
        clearedStatus.GetProperty("favorite").GetBoolean().Should().BeFalse();
        clearedStatus.GetProperty("hidden").GetBoolean().Should().BeFalse();
        clearedStatus.GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task ExportRefusesOverwriteWithoutConsent()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();
        var path = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "old");

        try
        {
            var refused = await host.RunAsync("library", "export", "--output", path);
            refused.Succeeded.Should().BeFalse();
            refused.StandardOutput.Should().Contain(LocalGameErrors.ExportConfirmation);

            var exported = await host.RunAsync(
                "library", "export", "--output", path, "--yes");
            exported.Succeeded.Should().BeTrue(exported.StandardOutput + exported.StandardError);
            var json = await File.ReadAllTextAsync(path);
            json.Should().Contain("\"schemaVersion\": 2").And.Contain("\"demo\"");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ExportFromAnotherSchemaIsRefusedWithoutWriting()
    {
        await using var host = await StartAsync(new ModuleServices());
        var path = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                games = new[]
                {
                    new
                    {
                        id = "legacy",
                        name = "Legacy",
                        executable = "/bin/true",
                    },
                },
            }));

        try
        {
            var imported = await host.RunAsync(
                "library", "import", "--from", "rook", "--file", path, "--yes");
            imported.Succeeded.Should().BeFalse();
            imported.StandardOutput.Should().Contain(LocalGameErrors.ExportInvalid);
            (await host.RunAsync("library", "status", "legacy")).Succeeded.Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task UnknownSortIsAStableRefusal()
    {
        await using var host = await StartAsync(new ModuleServices());
        var result = await host.RunAsync("library", "list", "--sort", "nope");
        result.Succeeded.Should().BeFalse();
        result.StandardOutput.Should().Contain(LocalGameErrors.Invalid);
    }

    [Fact]
    public async Task WineKindCarriesArchitectureAndDllOverrides()
    {
        var prefix = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"), "wine");
        await using var host = await StartAsync(new ModuleServices());

        var add = await host.RunAsync(
            "library", "add", "skyrim", "--name", "Skyrim", "--runner", "/bin/echo",
            "--runner-kind", "wine", "--wine-arch", "win32", "--prefix", prefix,
            "--dll-override", "d3d11=n;dxgi=b", "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "skyrim")).StandardOutput);
        status.GetProperty("runnerKind").GetString().Should().Be("wine");
        status.GetProperty("wineArch").GetString().Should().Be("win32");
        status.GetProperty("dllOverrides").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo(["d3d11", "dxgi"]);
        status.GetProperty("environmentKeys").EnumerateArray()
            .Select(value => value.GetString()).Should()
            .BeEquivalentTo(["WINEARCH", "WINEDLLOVERRIDES", "WINEPREFIX"]);
        status.GetProperty("command").GetString().Should().Be("/bin/echo /bin/true");

        (await host.RunAsync(
            "library", "add", "default-wine", "--name", "Default Wine",
            "--runner-kind", "wine", "--executable", "/bin/true")).Succeeded.Should().BeTrue();
        var defaultWine = Payload((await host.RunAsync(
            "--json", "library", "status", "default-wine")).StandardOutput);
        defaultWine.GetProperty("runner").GetString().Should().Be("wine");
        defaultWine.GetProperty("runnerKind").GetString().Should().Be("wine");
        defaultWine.GetProperty("command").GetString().Should().Be("wine /bin/true");
    }

    [Fact]
    public async Task ProtonGetsRunAndWrapperPrecedesTheProgram()
    {
        if (!OperatingSystem.IsLinux())
            return;
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "proton", "--name", "Proton", "--runner", "/bin/echo",
            "--runner-kind", "proton", "--executable", "/bin/true", "--args", "--foo"))
            .Succeeded.Should().BeTrue();

        var proton = Payload((await host.RunAsync(
            "--json", "library", "status", "proton")).StandardOutput);
        proton.GetProperty("command").GetString().Should()
            .Be("/bin/echo run /bin/true --foo");

        (await host.RunAsync(
            "library", "add", "wrapped", "--name", "Wrapped", "--executable", "/bin/true",
            "--wrapper", "/bin/echo,/bin/true")).Succeeded.Should().BeTrue();

        var wrapped = Payload((await host.RunAsync(
            "--json", "library", "status", "wrapped")).StandardOutput);
        wrapped.GetProperty("wrappers").EnumerateArray()
            .Select(value => value.GetString()).Should()
            .BeEquivalentTo(["/bin/echo", "/bin/true"]);
        wrapped.GetProperty("command").GetString().Should()
            .Be("/bin/echo /bin/true /bin/true");
    }

    [Fact]
    public async Task PrefixInitCreatesTheDirectoryAndRunsWineboot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var prefix = Path.Combine(root, "prefix");
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "skyrim", "--name", "Skyrim", "--runner", "/bin/true",
            "--runner-kind", "wine", "--prefix", prefix, "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var preview = await host.RunAsync("library", "prefix", "init", "skyrim");
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        Directory.Exists(prefix).Should().BeFalse();

        var init = await host.RunAsync("library", "prefix", "init", "skyrim", "--yes");
        init.Succeeded.Should().BeTrue(init.StandardOutput + init.StandardError);
        Directory.Exists(prefix).Should().BeTrue();
        var payload = Payload((await host.RunAsync(
            "--json", "library", "status", "skyrim")).StandardOutput);
        payload.GetProperty("prefixFound").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task PrefixInitRefusesASeparateNonWineRunner()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "native", "--name", "Native", "--executable", "/bin/true",
            "--prefix", Path.Combine(Path.GetTempPath(), "re-library-tests", "native")))
            .Succeeded.Should().BeTrue();

        var init = await host.RunAsync("library", "prefix", "init", "native", "--yes");
        init.Succeeded.Should().BeFalse();
        init.StandardOutput.Should().Contain(LocalGameErrors.PrefixUnsupported);
    }

    [Fact]
    public async Task DiscoversLutrisAndSteamRunnersWithoutStartingThem()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var lutris = Path.Combine(root, "lutris");
        var wine = Path.Combine(lutris, "runners", "wine", "wine-ge-8-26", "bin", "wine");
        Directory.CreateDirectory(Path.GetDirectoryName(wine)!);
        await File.WriteAllTextAsync(wine, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            wine,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var steam = Path.Combine(root, "steam");
        var proton = Path.Combine(steam, "steamapps", "common", "Proton 9.0", "proton");
        Directory.CreateDirectory(Path.GetDirectoryName(proton)!);
        Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        await File.WriteAllTextAsync(proton, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            proton,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_LUTRIS_DATA"] = lutris,
            ["RL_STEAM_ROOT"] = steam,
            ["RL_STEAM_HOME"] = root,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var result = await host.RunAsync("--json", "library", "runner", "list");
        result.Succeeded.Should().BeTrue(result.StandardOutput + result.StandardError);
        var payload = Payload(result.StandardOutput);
        var runners = payload.GetProperty("runners").EnumerateArray().ToArray();
        runners.Should().Contain(runner =>
            runner.GetProperty("kind").GetString() == "wine"
            && runner.GetProperty("source").GetString() == "Lutris"
            && runner.GetProperty("path").GetString() == wine);
        runners.Should().Contain(runner =>
            runner.GetProperty("kind").GetString() == "proton"
            && runner.GetProperty("source").GetString() == "Steam"
            && runner.GetProperty("path").GetString() == proton);
    }

    [Fact]
    public async Task InstallsManagedRunnerAndSelectsItByProfile()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var archiveSource = Path.Combine(root, "archive", "wine");
        var wine = Path.Combine(archiveSource, "bin", "wine");
        Directory.CreateDirectory(Path.GetDirectoryName(wine)!);
        await File.WriteAllTextAsync(wine, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            wine,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var archive = Path.Combine(root, "wine.zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, "archive"), archive);
        var sha = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var runners = Path.Combine(root, "runners");
        var cache = Path.Combine(root, "cache");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = cache,
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var url = new Uri(archive).AbsoluteUri;
        var preview = await host.RunAsync(
            "--json", "library", "runner", "install", "test-wine", "--kind", "wine",
            "--url", url, "--sha256", sha);
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        Directory.Exists(Path.Combine(runners, "test-wine")).Should().BeFalse();

        var install = await host.RunAsync(
            "--json", "library", "runner", "install", "test-wine", "--kind", "wine",
            "--url", url, "--sha256", sha, "--runner-version", "9.0", "--yes");
        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);
        var installed = Payload(install.StandardOutput);
        var executable = installed.GetProperty("executable").GetString()!;
        File.Exists(executable).Should().BeTrue();
        Path.IsPathRooted(executable).Should().BeTrue();

        var list = Payload((await host.RunAsync(
            "--json", "library", "runner", "list")).StandardOutput);
        list.GetProperty("runners").EnumerateArray().Should().Contain(runner =>
            runner.GetProperty("id").GetString() == "test-wine"
            && runner.GetProperty("source").GetString() == "managed");

        var select = await host.RunAsync(
            "library", "profile", "set", "demo", "default", "--runner-id", "test-wine");
        select.Succeeded.Should().BeTrue(select.StandardOutput + select.StandardError);
        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "demo")).StandardOutput);
        status.GetProperty("runnerId").GetString().Should().Be("test-wine");
        status.GetProperty("runner").GetString().Should().Be(executable);
        status.GetProperty("command").GetString().Should().Be(executable + " /bin/true");
        status.GetProperty("ready").GetBoolean().Should().BeTrue();

        var inUse = await host.RunAsync(
            "library", "runner", "remove", "test-wine", "--yes");
        inUse.Succeeded.Should().BeFalse();
        inUse.StandardOutput.Should().Contain(ManagedRunnerErrors.InUse);

        var removed = await host.RunAsync(
            "library", "runner", "remove", "test-wine", "--yes", "--force");
        removed.Succeeded.Should().BeTrue(removed.StandardOutput + removed.StandardError);
        Directory.Exists(Path.Combine(runners, "test-wine")).Should().BeFalse();
    }

    [Fact]
    public async Task ManagedRunnerChecksumMismatchLeavesNoRecord()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var archiveSource = Path.Combine(root, "archive", "wine");
        var wine = Path.Combine(archiveSource, "bin", "wine");
        Directory.CreateDirectory(Path.GetDirectoryName(wine)!);
        await File.WriteAllTextAsync(wine, "#!/bin/sh\nexit 0\n");
        var archive = Path.Combine(root, "wine.zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, "archive"), archive);
        var runners = Path.Combine(root, "runners");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var failed = await host.RunAsync(
            "library", "runner", "install", "bad", "--kind", "wine",
            "--url", new Uri(archive).AbsoluteUri, "--sha256", new string('0', 64), "--yes");
        failed.Succeeded.Should().BeFalse();
        failed.StandardOutput.Should().Contain(ManagedRunnerErrors.ChecksumMismatch);
        Directory.Exists(Path.Combine(runners, "bad")).Should().BeFalse();
        var list = Payload((await host.RunAsync(
            "--json", "library", "runner", "list")).StandardOutput);
        list.GetProperty("runners").EnumerateArray().Should().NotContain(runner =>
            runner.GetProperty("id").GetString() == "bad");
    }

    [Fact]
    public async Task InstallsManagedRunnerFromTarGz()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var source = Path.Combine(root, "archive");
        var wine = Path.Combine(source, "wine", "bin", "wine");
        Directory.CreateDirectory(Path.GetDirectoryName(wine)!);
        await File.WriteAllTextAsync(wine, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            wine,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tar = Path.Combine(root, "wine.tar");
        TarFile.CreateFromDirectory(source, tar, includeBaseDirectory: false);
        var tarGz = tar + ".gz";
        await using (var input = File.OpenRead(tar))
        await using (var output = File.Create(tarGz))
        await using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            await input.CopyToAsync(gzip);
        }

        var sha = Convert.ToHexStringLower(
            SHA512.HashData(await File.ReadAllBytesAsync(tarGz)));
        var runners = Path.Combine(root, "runners");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var install = await host.RunAsync(
            "--json", "library", "runner", "install", "tar-wine", "--kind", "wine",
            "--url", new Uri(tarGz).AbsoluteUri, "--sha512", sha, "--yes");
        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);
        var executable = Payload(install.StandardOutput).GetProperty("executable").GetString()!;
        File.Exists(executable).Should().BeTrue();
    }

    [Fact]
    public async Task ManagedRunnerRefusesAnUnsupportedArchiveFormat()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var archive = Path.Combine(root, "wine.7z");
        var payload = new byte[1024];
        Array.Fill(payload, (byte)0xAA);
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }.CopyTo(payload, 0);
        await File.WriteAllBytesAsync(archive, payload);
        var sha = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var runners = Path.Combine(root, "runners");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var install = await host.RunAsync(
            "library", "runner", "install", "unsupported-wine", "--kind", "wine",
            "--url", new Uri(archive).AbsoluteUri, "--sha256", sha, "--yes");

        install.Succeeded.Should().BeFalse();
        install.StandardOutput.Should().Contain(ManagedRunnerErrors.ArchiveInvalid);
        Directory.Exists(Path.Combine(runners, "unsupported-wine")).Should().BeFalse();
    }

    private const string XzTarFixture =
        "/Td6WFoAAATm1rRGBMCwAYBQIQEWAAAAAAAAAAIIjFzgJ/8AqF0AO5pKHwlEVe50sSyn3OUPG5T/"
        + "ovbAp+Fgx3m/WVaU8nf9eTM9bvYZbDgsrdIWoB9NU2vLBqnJlIH/ZpB0uHgJcsja/kgeubs2dw+Mr827n7l/"
        + "rG0B4X+CdIuZFKcvj9nQSPsYZ829XkZHw4Gsl0l9x/9bd+mX6+FlQJ+2UIUMRJszA4/39Vj/m72rCv7dey0fYUO"
        + "aDExD+kimZZEWgYlPg3VGtl4Lf2AAAAwYSTvnWefiAAHMAYBQAAApu/oZscRn+wIAAAAABFla";

    private const string ZstdTarFixture =
        "KLUv/WQAJ90EANLFEhegJ20GfnPhGk5zAAjfmy9721iNGuGTAkbN/zJTgIUpMYmjKAcQMDXrVnZoIIZQU06h2DUM"
        + "knPoqYiucs2/O/S96mf9ads1DsQgAhsAaX0xPUQABQVABXhJngwDgDbo5wrElQ6y2BgwF7CZU4EDhALIAgYDqgEd"
        + "VpDBQKygDah4AYgGiBZogIKhcADYKgCpwQsAkxXL7ASKtV9CSQ==";

    [Theory]
    [InlineData("xz", XzTarFixture)]
    [InlineData("zstd", ZstdTarFixture)]
    public async Task ManagedRunnerInstallsFromACompressedTar(
        string decompressor,
        string archiveBase64)
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var archive = Path.Combine(
            root, "wine.tar." + (decompressor == "xz" ? "xz" : "zst"));
        await File.WriteAllBytesAsync(archive, Convert.FromBase64String(archiveBase64));
        var sha = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var runners = Path.Combine(root, "runners");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var install = await host.RunAsync(
            "--json", "library", "runner", "install", "compressed-wine", "--kind", "wine",
            "--url", new Uri(archive).AbsoluteUri, "--sha256", sha, "--yes");

        if (!ExecutableOnPath(decompressor))
        {
            install.Succeeded.Should().BeFalse();
            (install.StandardOutput + install.StandardError)
                .Should().Contain(ManagedRunnerErrors.ArchiveInvalid);
            Directory.Exists(Path.Combine(runners, "compressed-wine")).Should().BeFalse();
            return;
        }

        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);
        var executable = Payload(install.StandardOutput).GetProperty("executable").GetString()!;
        File.Exists(executable).Should().BeTrue();
        var bin = Path.GetDirectoryName(executable)!;
        new FileInfo(Path.Combine(bin, "wine64")).LinkTarget.Should().Be("wine");
    }

    [Fact]
    public async Task ManagedRunnerRefusesAMalformedCompressedTar()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var archive = Path.Combine(root, "wine.tar.xz");
        var payload = new byte[1024];
        Array.Fill(payload, (byte)0xAA);
        new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 }.CopyTo(payload, 0);
        await File.WriteAllBytesAsync(archive, payload);
        var sha = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var runners = Path.Combine(root, "runners");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var install = await host.RunAsync(
            "library", "runner", "install", "broken-wine", "--kind", "wine",
            "--url", new Uri(archive).AbsoluteUri, "--sha256", sha, "--yes");

        install.Succeeded.Should().BeFalse();
        install.StandardOutput.Should().Contain(ManagedRunnerErrors.ArchiveInvalid);
        Directory.Exists(Path.Combine(runners, "broken-wine")).Should().BeFalse();
    }

    [Fact]
    public async Task CatalogInstallsByIdAndUpdatesInstalledRunners()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var archiveSource = Path.Combine(root, "archive", "wine");
        var wine = Path.Combine(archiveSource, "bin", "wine");
        Directory.CreateDirectory(Path.GetDirectoryName(wine)!);
        await File.WriteAllTextAsync(wine, "#!/bin/sh\nexit 0\n");
        var archive = Path.Combine(root, "wine.zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, "archive"), archive);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var catalogPath = Path.Combine(root, "catalog.json");
        var runners = Path.Combine(root, "runners");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_ROOT"] = runners,
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_RUNNERS_CATALOG"] = catalogPath,
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
        };

        static string Catalog(string version, string url, string hash) =>
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                entries = new[]
                {
                    new
                    {
                        id = "catalog-wine",
                        kind = "wine",
                        version,
                        url,
                        hash,
                        hashAlgorithm = "sha256",
                        bytes = 1,
                    },
                },
            });

        var url = new Uri(archive).AbsoluteUri;
        await File.WriteAllTextAsync(catalogPath, Catalog("1.0", url, hash));
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var catalog = Payload((await host.RunAsync(
            "--json", "library", "runner", "catalog")).StandardOutput);
        catalog.GetProperty("entries").GetArrayLength().Should().Be(1);
        catalog.GetProperty("entries")[0].GetProperty("id").GetString().Should()
            .Be("catalog-wine");

        var install = await host.RunAsync(
            "--json", "library", "runner", "install", "catalog-wine", "--yes");
        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);

        var upToDate = Payload((await host.RunAsync(
            "--json", "library", "runner", "update", "--all", "--check")).StandardOutput);
        upToDate.GetProperty("entries")[0].GetProperty("status").GetString().Should()
            .Be("up-to-date");

        await File.WriteAllTextAsync(catalogPath, Catalog("2.0", url, hash));
        var available = Payload((await host.RunAsync(
            "--json", "library", "runner", "update", "--all", "--check")).StandardOutput);
        available.GetProperty("entries")[0].GetProperty("status").GetString().Should()
            .Be("available");

        var update = await host.RunAsync(
            "--json", "library", "runner", "update", "--all", "--yes");
        update.Succeeded.Should().BeTrue(update.StandardOutput + update.StandardError);
        var updated = Payload(update.StandardOutput);
        updated.GetProperty("entries")[0].GetProperty("status").GetString().Should()
            .Be("updated");

        var list = Payload((await host.RunAsync(
            "--json", "library", "runner", "list")).StandardOutput);
        list.GetProperty("runners").EnumerateArray().Should().Contain(runner =>
            runner.GetProperty("id").GetString() == "catalog-wine"
            && runner.GetProperty("version").GetString() == "2.0");
    }

    [Fact]
    public async Task EmbeddedCatalogContainsPinnedWineAndProtonOffers()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_RUNNERS_CATALOG"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var catalog = Payload((await host.RunAsync(
            "--json", "library", "runner", "catalog")).StandardOutput);
        var entries = catalog.GetProperty("entries").EnumerateArray().ToArray();
        entries.Should().Contain(entry =>
            entry.GetProperty("id").GetString() == "wine-vanilla-12.0-rc2"
            && entry.GetProperty("kind").GetString() == "wine"
            && entry.GetProperty("hashAlgorithm").GetString() == "sha256");
        entries.Should().Contain(entry =>
            entry.GetProperty("id").GetString() == "proton-ge-11-16"
            && entry.GetProperty("kind").GetString() == "proton");
        entries.Should().Contain(entry =>
            entry.GetProperty("id").GetString() == "proton-ge-11-18"
            && entry.GetProperty("hashAlgorithm").GetString() == "sha512");
        entries.Should().Contain(entry =>
            entry.GetProperty("id").GetString()!.StartsWith("proton-cachyos-", StringComparison.Ordinal)
            && entry.GetProperty("hashAlgorithm").GetString() == "sha512"
            && entry.GetProperty("kind").GetString() == "proton");
    }

    [Fact]
    public async Task EmbeddedComponentCatalogListsDxvkAndVkd3d()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_COMPONENTS_CATALOG"] = "",
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var catalog = Payload((await host.RunAsync(
            "--json", "library", "component", "list")).StandardOutput);
        var components = catalog.GetProperty("components").EnumerateArray().ToArray();
        components.Should().Contain(component =>
            component.GetProperty("id").GetString() == "dxvk-doitsujin-3.2.1"
            && component.GetProperty("kind").GetString() == "dxvk"
            && component.GetProperty("installed").GetBoolean() == false);
        components.Should().Contain(component =>
            component.GetProperty("id").GetString() == "dxvk-sarek-1.14.1"
            && component.GetProperty("kind").GetString() == "dxvk");
        components.Should().Contain(component =>
            component.GetProperty("id").GetString() == "vkd3d-proton-3.2"
            && component.GetProperty("kind").GetString() == "vkd3d");
        components.Should().Contain(component =>
            component.GetProperty("id").GetString() == "vkd3d-lutris-2.14"
            && component.GetProperty("kind").GetString() == "vkd3d");
    }

    [Fact]
    public async Task ComponentInstallApplyStatusAndRevertRoundTrips()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-component-tests", Guid.NewGuid().ToString("n"));
        var archive = CreateComponentArchive(
            Path.Combine(root, "dxvk"),
            "dxvk-test",
            "x32",
            ["d3d9", "d3d10core", "d3d11", "dxgi"]);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var catalogPath = Path.Combine(root, "components.json");
        await File.WriteAllTextAsync(catalogPath, ComponentCatalogJson("dxvk-test", "dxvk",
            "9.9", archive, hash, new FileInfo(archive).Length));
        var prefix = CreatePrefix(root, "win64");
        var executable = Path.Combine(prefix, "drive_c", "game.exe");
        await File.WriteAllTextAsync(executable, "game");
        var original = Path.Combine(prefix, "drive_c", "windows", "system32", "d3d11.dll");
        await File.WriteAllTextAsync(original, "original");
        var settings = ComponentSettings(root, catalogPath);
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var add = await host.RunAsync(
            "--json", "library", "add", "skyrim", "--name", "Skyrim",
            "--runner", "wine", "--runner-kind", "wine", "--prefix", prefix,
            "--executable", executable, "--dll-override", "d3d11=b");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var preview = Payload((await host.RunAsync(
            "--json", "library", "component", "install", "dxvk")).StandardOutput);
        preview.GetProperty("preview").GetBoolean().Should().BeTrue();
        preview.GetProperty("componentId").GetString().Should().Be("dxvk-test");

        var install = await host.RunAsync(
            "--json", "library", "component", "install", "dxvk", "--yes");
        install.Succeeded.Should().BeTrue(install.StandardOutput + install.StandardError);
        Payload(install.StandardOutput).GetProperty("files").GetInt32().Should().Be(8);

        var apply = await host.RunAsync(
            "--json", "library", "component", "apply", "skyrim", "dxvk", "--yes");
        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        var applied = Payload(apply.StandardOutput);
        applied.GetProperty("prefix").GetString().Should().Be(Path.GetFullPath(prefix));
        File.ReadAllText(original).Should().NotBe("original");
        File.Exists(Path.Combine(
            prefix, "drive_c", "windows", "syswow64", "d3d9.dll")).Should().BeTrue();

        var status = Payload((await host.RunAsync(
            "--json", "library", "component", "status", "skyrim")).StandardOutput);
        status.GetProperty("initialized").GetBoolean().Should().BeTrue();
        status.GetProperty("arch").GetString().Should().Be("win64");
        status.GetProperty("components").GetArrayLength().Should().Be(1);

        var again = await host.RunAsync(
            "library", "component", "apply", "skyrim", "dxvk", "--yes");
        again.Succeeded.Should().BeFalse();
        (again.StandardOutput + again.StandardError).Should()
            .Contain("component.already-applied");

        var exportPath = Path.Combine(root, "library.json");
        (await host.RunAsync(
            "library", "export", "--output", exportPath)).Succeeded.Should().BeTrue();
        var exported = JsonDocument.Parse(await File.ReadAllTextAsync(exportPath));
        var overrides = exported.RootElement.GetProperty("games")[0]
            .GetProperty("profiles")[0].GetProperty("dllOverrides");
        overrides.GetProperty("d3d11").GetString().Should().Be("n,b");
        overrides.GetProperty("dxgi").GetString().Should().Be("n,b");

        var revert = await host.RunAsync(
            "--json", "library", "component", "revert", "skyrim", "dxvk", "--yes");
        revert.Succeeded.Should().BeTrue(revert.StandardOutput + revert.StandardError);
        File.ReadAllText(original).Should().Be("original");
        File.Exists(Path.Combine(
            prefix, "drive_c", "windows", "syswow64", "d3d9.dll")).Should().BeFalse();

        var export2 = Path.Combine(root, "library2.json");
        (await host.RunAsync(
            "library", "export", "--output", export2)).Succeeded.Should().BeTrue();
        var exported2 = JsonDocument.Parse(await File.ReadAllTextAsync(export2));
        var overrides2 = exported2.RootElement.GetProperty("games")[0]
            .GetProperty("profiles")[0].GetProperty("dllOverrides");
        overrides2.GetProperty("d3d11").GetString().Should().Be("b");
        overrides2.TryGetProperty("dxgi", out _).Should().BeFalse();

        var remove = await host.RunAsync(
            "--json", "library", "component", "remove", "dxvk-test", "--yes");
        remove.Succeeded.Should().BeTrue(remove.StandardOutput + remove.StandardError);
        Directory.Exists(Path.Combine(root, "components", "dxvk-test")).Should().BeFalse();
    }

    [Fact]
    public async Task Win32PrefixUsesX86DllsAndUninitializedPrefixIsRefused()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-component-tests", Guid.NewGuid().ToString("n"));
        var archive = CreateComponentArchive(
            Path.Combine(root, "vkd3d"),
            "vkd3d-test",
            "x86",
            ["d3d12", "d3d12core"]);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var catalogPath = Path.Combine(root, "components.json");
        await File.WriteAllTextAsync(catalogPath, ComponentCatalogJson("vkd3d-test", "vkd3d",
            "9.9", archive, hash, new FileInfo(archive).Length));
        var prefix = CreatePrefix(root, "win32");
        var executable = Path.Combine(prefix, "drive_c", "game.exe");
        await File.WriteAllTextAsync(executable, "game");
        var settings = ComponentSettings(root, catalogPath);
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        (await host.RunAsync(
            "library", "add", "win32game", "--name", "Win32",
            "--runner", "wine", "--runner-kind", "wine", "--wine-arch", "win32",
            "--prefix", prefix, "--executable", executable)).Succeeded.Should().BeTrue();
        (await host.RunAsync(
            "library", "component", "install", "vkd3d", "--yes")).Succeeded.Should().BeTrue();
        var apply = await host.RunAsync(
            "library", "component", "apply", "win32game", "vkd3d", "--yes");
        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        File.Exists(Path.Combine(
            prefix, "drive_c", "windows", "system32", "d3d12.dll")).Should().BeTrue();
        Directory.Exists(Path.Combine(
            prefix, "drive_c", "windows", "syswow64")).Should().BeFalse();
        (await host.RunAsync(
            "library", "component", "revert", "win32game", "vkd3d", "--yes"))
            .Succeeded.Should().BeTrue();

        var emptyPrefix = Path.Combine(root, "empty-prefix");
        Directory.CreateDirectory(emptyPrefix);
        (await host.RunAsync(
            "library", "add", "empty", "--name", "Empty", "--runner", "wine",
            "--runner-kind", "wine", "--prefix", emptyPrefix,
            "--executable", executable)).Succeeded.Should().BeTrue();
        var refused = await host.RunAsync(
            "library", "component", "apply", "empty", "vkd3d", "--yes");
        refused.Succeeded.Should().BeFalse();
        (refused.StandardOutput + refused.StandardError).Should()
            .Contain("component.prefix-missing");
        var status = Payload((await host.RunAsync(
            "--json", "library", "component", "status", "empty")).StandardOutput);
        status.GetProperty("prefixExists").GetBoolean().Should().BeTrue();
        status.GetProperty("initialized").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void ComponentArchDirectoriesResolveToExpectedLayout()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-component-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(Path.Combine(root, "system32"));
        var win64 = new PrefixLayout(
            root,
            true,
            Path.Combine(root, "system32"),
            Path.Combine(root, "syswow64"));
        win64.Destination("x64").Should().Be(Path.Combine(root, "system32"));
        win64.Destination("x86").Should().Be(Path.Combine(root, "syswow64"));
        var win32 = new PrefixLayout(
            root,
            false,
            Path.Combine(root, "system32"),
            null);
        win32.Destination("x86").Should().Be(Path.Combine(root, "system32"));
        win32.Destination("x64").Should().BeNull();
    }

    private static Dictionary<string, string> ComponentSettings(
        string root,
        string catalogPath) => new(StringComparer.Ordinal)
        {
            ["RL_COMPONENTS_ROOT"] = Path.Combine(root, "components"),
            ["RL_COMPONENTS_CACHE"] = Path.Combine(root, "cache"),
            ["RL_COMPONENTS_CATALOG"] = catalogPath,
            ["RL_RUNNERS_ROOT"] = Path.Combine(root, "runners"),
            ["RL_RUNNERS_CACHE"] = Path.Combine(root, "runner-cache"),
            ["RL_RUNNERS_CATALOG"] = "",
            ["RL_STEAM_ROOT"] = "",
            ["RELIB_STEAM_ROOT"] = "",
            ["RL_STEAM_HOME"] = root,
            ["RL_LUTRIS_DATA"] = "",
            ["RL_LUTRIS_CONFIG"] = "",
        };

    private static string CreatePrefix(string root, string arch)
    {
        var prefix = Path.Combine(root, "prefix-" + arch);
        Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "windows", "system32"));
        if (arch == "win64")
            Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "windows", "syswow64"));
        File.WriteAllText(
            Path.Combine(prefix, "system.reg"),
            "WINE REGISTRY Version 2\n#arch=" + arch + "\n");
        return prefix;
    }

    private static string CreateComponentArchive(
        string root,
        string name,
        string x86Directory,
        IReadOnlyList<string> dlls)
    {
        var source = Path.Combine(root, "source", name);
        foreach (var arch in new[] { "x64", x86Directory })
        {
            var directory = Path.Combine(source, arch);
            Directory.CreateDirectory(directory);
            foreach (var dll in dlls)
                File.WriteAllText(Path.Combine(directory, dll + ".dll"), arch + "-" + dll);
        }

        Directory.CreateDirectory(root);
        var archive = Path.Combine(root, name + ".zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, "source"), archive);
        return archive;
    }

    private static string ComponentCatalogJson(
        string id,
        string kind,
        string version,
        string archive,
        string hash,
        long bytes) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            entries = new[]
            {
                new
                {
                    id,
                    kind,
                    version,
                    url = new Uri(archive).AbsoluteUri,
                    hash,
                    hashAlgorithm = "sha256",
                    bytes,
                },
            },
        });

    [Fact]
    public async Task PrefixToolsRunWinetricksWinecfgAndRegedit()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tool-tests", Guid.NewGuid().ToString("n"));
        var prefix = CreatePrefix(root, "win64");
        var game = Path.Combine(prefix, "drive_c", "game.exe");
        await File.WriteAllTextAsync(game, "game");
        var log = Path.Combine(root, "tool.log");
        var wine = Path.Combine(root, "wine");
        await File.WriteAllTextAsync(
            wine,
            "#!/bin/sh\nprintf 'wine:%s\\n' \"$*\" >> \"$TOOL_LOG\"\nexit 0\n");
        MakeExecutable(wine);
        var winetricks = Path.Combine(root, "winetricks");
        await File.WriteAllTextAsync(
            winetricks,
            "#!/bin/sh\nprintf 'winetricks:%s|%s|%s\\n' \"$WINEPREFIX\" \"$WINE\" \"$*\" >> \"$TOOL_LOG\"\nexit 0\n");
        MakeExecutable(winetricks);
        var regFile = Path.Combine(root, "settings.reg");
        await File.WriteAllTextAsync(regFile, "REGEDIT4\n");
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_WINETRICKS"] = winetricks;
        settings["RL_COMPONENTS_CATALOG"] = "";
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var add = await host.RunAsync(
            "--json", "library", "add", "toolgame", "--name", "Tool",
            "--runner", wine, "--runner-kind", "wine", "--prefix", prefix,
            "--executable", game, "--env", "TOOL_LOG=" + log);
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var winetricksRun = await host.RunAsync(
            "--json", "library", "prefix", "winetricks", "toolgame",
            "corefonts vcrun2019", "--yes");
        winetricksRun.Succeeded.Should().BeTrue(
            winetricksRun.StandardOutput + winetricksRun.StandardError);
        var winetricksPayload = Payload(winetricksRun.StandardOutput);
        winetricksPayload.GetProperty("exitCode").GetInt32().Should().Be(0);
        winetricksPayload.GetProperty("tool").GetString().Should().Be("winetricks");
        var winetricksLog = await WaitForTextAsync(log, "winetricks:");
        winetricksLog.Should().Contain(
            "winetricks:" + prefix + "|" + wine + "|corefonts vcrun2019");

        var winecfg = await host.RunAsync(
            "--json", "library", "prefix", "winecfg", "toolgame", "--yes");
        winecfg.Succeeded.Should().BeTrue(winecfg.StandardOutput + winecfg.StandardError);
        Payload(winecfg.StandardOutput).GetProperty("processId").GetString()
            .Should().NotBeNullOrWhiteSpace();
        (await WaitForTextAsync(log, "wine:winecfg")).Should().Contain("wine:winecfg");

        var regedit = await host.RunAsync(
            "--json", "library", "prefix", "regedit", "toolgame",
            "--file", regFile, "--yes");
        regedit.Succeeded.Should().BeTrue(regedit.StandardOutput + regedit.StandardError);
        (await WaitForTextAsync(log, "wine:regedit"))
            .Should().Contain("wine:regedit " + regFile);
    }

    [Fact]
    public async Task PrefixToolsRefuseUninitializedPrefixAndMissingWinetricks()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tool-tests", Guid.NewGuid().ToString("n"));
        var emptyPrefix = Path.Combine(root, "empty");
        Directory.CreateDirectory(emptyPrefix);
        var game = Path.Combine(root, "game.exe");
        await File.WriteAllTextAsync(game, "game");
        var wine = Path.Combine(root, "wine");
        await File.WriteAllTextAsync(wine, "#!/bin/sh\nexit 0\n");
        MakeExecutable(wine);
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_WINETRICKS"] = Path.Combine(root, "missing-winetricks");
        settings["RL_COMPONENTS_CATALOG"] = "";
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        await host.RunAsync(
            "library", "add", "unready", "--name", "Unready",
            "--runner", wine, "--runner-kind", "wine", "--prefix", emptyPrefix,
            "--executable", game);
        var uninitialized = await host.RunAsync(
            "library", "prefix", "winetricks", "unready", "corefonts", "--yes");
        uninitialized.Succeeded.Should().BeFalse();
        (uninitialized.StandardOutput + uninitialized.StandardError)
            .Should().Contain("library.prefix-uninitialized");

        var prefix = CreatePrefix(root, "win64");
        await host.RunAsync(
            "library", "add", "ready", "--name", "Ready",
            "--runner", wine, "--runner-kind", "wine", "--prefix", prefix,
            "--executable", game);
        var missing = await host.RunAsync(
            "library", "prefix", "winetricks", "ready", "corefonts", "--yes");
        missing.Succeeded.Should().BeFalse();
        (missing.StandardOutput + missing.StandardError)
            .Should().Contain("library.tool-missing");
    }

    [Fact]
    public async Task DoctorReportsPrefixAndWinetricksProblems()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tool-tests", Guid.NewGuid().ToString("n"));
        var store = new InMemoryStore();
        var repository = new LibraryRecipeStore(store);
        await repository.AddAsync(new LocalGame(
            "wine",
            "Wine",
            Profiles:
            [
                new LocalLaunchProfile(
                    "default", "Default", "/missing/game.exe", "wine",
                    Prefix: Path.Combine(root, "missing-prefix"),
                    RunnerKind: LibraryRunnerKinds.Wine,
                    IsDefault: true),
            ]));
        var options = new ModuleOptions(
            false, null, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_WINETRICKS"] = Path.Combine(root, "missing-winetricks"),
            }).WithSettings(["RL_WINETRICKS"]);

        var local = await new LibraryDoctorProbe(repository).InspectAsync();
        var compat = await new CompatibilityDoctorProbe(repository, options).InspectAsync();
        var findings = local.Concat(compat).ToArray();

        findings.Select(finding => finding.Code).Should().Contain(
            LibraryDoctorProbe.ExecutableMissing);
        findings.Select(finding => finding.Code).Should().Contain(
            CompatibilityDoctorProbe.PrefixMissing);
        findings.Select(finding => finding.Code).Should().Contain(
            CompatibilityDoctorProbe.WinetricksMissing);
    }

    [Fact]
    public async Task DoctorReportsMissingComponentFilesAndOverrides()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tool-tests", Guid.NewGuid().ToString("n"));
        var prefix = CreatePrefix(root, "win64");
        var componentRoot = Path.Combine(root, "component");
        var source = Path.Combine(componentRoot, "x64", "d3d11.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "dxvk");
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(source)));
        var component = new ManagedComponent(
            "dxvk-test", "dxvk", "1.0", componentRoot,
            new Uri(source).AbsoluteUri, hash, "sha256", 4,
            [new ManagedComponentFile("x64", "d3d11.dll", "x64/d3d11.dll", hash, 4)],
            DateTimeOffset.UtcNow);
        var layout = PrefixComponents.ReadLayout(prefix);
        PrefixComponents.Apply(
            layout,
            component,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["d3d11"] = null },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["d3d11"] = "n,b" });
        File.Delete(Path.Combine(prefix, "drive_c", "windows", "system32", "d3d11.dll"));

        var store = new InMemoryStore();
        var repository = new LibraryRecipeStore(store);
        await repository.AddAsync(new LocalGame(
            "broken",
            "Broken",
            Profiles:
            [
                new LocalLaunchProfile(
                    "default", "Default", "/missing/game.exe", "wine",
                    Prefix: prefix,
                    RunnerKind: LibraryRunnerKinds.Wine,
                    IsDefault: true),
            ]));
        var findings = await new CompatibilityDoctorProbe(
            repository,
            new ModuleOptions(
                false, null, new Dictionary<string, string>(StringComparer.Ordinal))
                .WithSettings(["RL_WINETRICKS"])).InspectAsync();

        var codes = findings.Select(finding => finding.Code).ToArray();
        codes.Should().Contain(CompatibilityDoctorProbe.ComponentFilesMissing);
        codes.Should().Contain(CompatibilityDoctorProbe.ComponentOverridesMissing);
    }

    [Fact]
    public async Task PlayForAGameEntryReturnsTheGamesTypedCommand()
    {
        await using var host = await StartAsync(new ModuleServices());
        host.GameStatuses.Add(new FakeGameStatus(
            "eco:test", "Test Game", "rl test play --allow-launch"));

        var play = await host.RunAsync("--json", "library", "play", "eco:test");

        play.Succeeded.Should().BeTrue(play.StandardOutput + play.StandardError);
        var entry = Payload(play.StandardOutput).GetProperty("entry");
        entry.GetProperty("id").GetString().Should().Be("eco:test");
        entry.GetProperty("next").GetString().Should().Be("rl test play --allow-launch");
    }

    [Fact]
    public async Task PlayDoesNotApplyGameContentWithLaunchConsentAlone()
    {
        await using var host = await StartAsync(new ModuleServices());
        host.GameStatuses.Add(new FakeGameStatus("eco:test", "Test Game", "rl test play")
        {
            TargetFacts = new Dictionary<string, string>
            {
                ["launch.kind"] = "test:launch", ["launch.deploy"] = "true",
            },
        });
        var result = await host.RunAsync("--json", "library", "play", "eco:test",
            "--target", "main", "--allow-launch");
        result.Succeeded.Should().BeTrue(result.StandardOutput + result.StandardError);
        var preview = Payload(result.StandardOutput);
        preview.GetProperty("accepted").GetBoolean().Should().BeFalse();
        preview.GetProperty("next").GetString().Should().Contain("--target main --allow-write --allow-launch");
    }

    [Fact]
    public async Task SupervisedPlayRunsThroughThePlatformLaunchWorkflow()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var play = await host.RunAsync(
            "--json", "library", "play", "demo", "--allow-launch");
        play.Succeeded.Should().BeTrue(play.StandardOutput + play.StandardError);
        var payload = Payload(play.StandardOutput);
        payload.GetProperty("accepted").GetBoolean().Should().BeTrue();
        payload.GetProperty("supervised").GetBoolean().Should().BeTrue();
        payload.GetProperty("exitCode").GetInt32().Should().Be(0);

        var sessions = Payload((await host.RunAsync(
            "--json", "library", "sessions")).StandardOutput);
        sessions.GetProperty("sessions").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task PlayGatesOnTheSelectedProfileNotTheDefaultProfile()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo",
            "--executable", "/definitely/not/a/game")).Succeeded.Should().BeTrue();
        (await host.RunAsync(
            "library", "profile", "add", "demo", "alt", "--name", "Alt",
            "--executable", "/bin/true")).Succeeded.Should().BeTrue();

        var preview = await host.RunAsync("--json", "library", "play", "demo", "--target", "alt");
        Payload(preview.StandardOutput).GetProperty("next").GetString()
            .Should().Be("rl library play demo --target alt --allow-launch");

        var alt = await host.RunAsync(
            "--json", "library", "play", "demo", "--target", "alt", "--allow-launch");
        alt.Succeeded.Should().BeTrue(alt.StandardOutput + alt.StandardError);

        var missing = await host.RunAsync(
            "library", "play", "demo", "--target", "default", "--allow-launch");
        missing.Succeeded.Should().BeFalse();
        missing.StandardOutput.Should().Contain(LocalGameErrors.ExecutableMissing);
    }

    [Fact]
    public async Task SessionsFilterAcceptsTheLocalShortIdAndTheFullGameId()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();
        (await host.RunAsync(
            "--json", "library", "play", "demo", "--allow-launch"))
            .Succeeded.Should().BeTrue();

        foreach (var game in new[] { "demo", "library:demo" })
        {
            var sessions = await host.RunAsync(
                "--json", "library", "sessions", "--game", game);
            sessions.Succeeded.Should().BeTrue(sessions.StandardOutput + sessions.StandardError);
            Payload(sessions.StandardOutput).GetProperty("sessions").GetArrayLength().Should().Be(1);
        }
    }

    [Fact]
    public async Task DetachedPlayRecordsAPlatformSessionAndRefusesAnUnmanagedStop()
    {
        await using var host = await StartAsync(new ModuleServices());
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var play = await host.RunAsync(
            "--json", "library", "play", "demo", "--allow-launch", "--untracked");
        play.Succeeded.Should().BeTrue(play.StandardOutput + play.StandardError);
        var payload = Payload(play.StandardOutput);
        payload.GetProperty("accepted").GetBoolean().Should().BeTrue();
        payload.GetProperty("supervised").GetBoolean().Should().BeFalse();
        payload.GetProperty("processId").GetString().Should().NotBeNullOrWhiteSpace();

        var running = Payload((await host.RunAsync(
            "--json", "library", "running")).StandardOutput);
        running.GetProperty("sessions").GetArrayLength().Should().Be(1);
        var history = Payload((await host.RunAsync(
            "--json", "library", "sessions")).StandardOutput);
        history.GetProperty("sessions").GetArrayLength().Should().Be(1);

        var stop = await host.RunAsync("library", "stop", "demo", "--yes");
        stop.Succeeded.Should().BeFalse();
        (stop.StandardOutput + stop.StandardError).Should()
            .Contain(Re.Module.Library.LibraryErrors.SessionUntracked);
    }

    [Fact]
    public async Task StopStopsTheManagedProcessForAPlatformSession()
    {
        var store = new InMemoryStore();
        var playStats = new PlayStatsService(store);
        await playStats.BeginAsync(new PlaySessionStart(
            "library:demo",
            "Demo",
            SessionId: "session-1",
            InstanceId: "default",
            InstanceName: "Default",
            Source: PlaySessionSources.Library,
            Tracking: PlayTrackingModes.Detached,
            ProcessId: 4242));
        var managed = new FakeManagedProcesses(
            new ManagedProcessStatus(
                "managed-1", 4242, Running: true, ExitCode: null, OutputPath: null,
                StartedAt: DateTimeOffset.UtcNow, Error: null));
        var services = new ModuleServices();
        services.Provide<IStore>(store);
        services.Provide<IPlayStats>(playStats);
        services.Provide<IPlayTracker>(playStats);
        services.Provide<IManagedProcessHost>(managed);
        await using var host = await StartAsync(services);
        (await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true"))
            .Succeeded.Should().BeTrue();

        var stop = await host.RunAsync("library", "stop", "demo", "--yes");

        stop.Succeeded.Should().BeTrue(stop.StandardOutput + stop.StandardError);
        managed.Stopped.Should().Contain("managed-1");
    }

    [Fact]
    public async Task InstallerPlansRunsAndAddsAGame()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var source = Path.Combine(root, "source", "bin");
        Directory.CreateDirectory(source);
        var script = Path.Combine(source, "game.sh");
        var output = Path.Combine(root, "ran.txt");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nprintf ran > \"$OUT\"\n");
        var archive = Path.Combine(root, "payload.zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, "source"), archive);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var install = Path.Combine(root, "install");
        var recipePath = Path.Combine(root, "recipe.json");
        var recipe = new
        {
            schemaVersion = 1,
            id = "installer-test",
            name = "Installer Test",
            game = new
            {
                id = "installed",
                name = "Installed",
                executable = "bin/game.sh",
                runner = "native",
                runnerKind = "native",
            },
            stages = new object[]
            {
                new
                {
                    name = "fetch",
                    consent = "Download and unpack",
                    steps = new object[]
                    {
                        new
                        {
                            type = "download",
                            url = new Uri(archive).AbsoluteUri,
                            hash,
                            hashAlgorithm = "sha256",
                            to = "payload.zip",
                            bytes = new FileInfo(archive).Length,
                        },
                        new { type = "extract", archive = "payload.zip", to = "." },
                        new { type = "chmodx", path = "bin/game.sh" },
                    },
                },
                new
                {
                    name = "configure",
                    irreversible = false,
                    steps = new object[]
                    {
                        new { type = "write_file", path = "config.ini", content = "key=value\n" },
                        new
                        {
                            type = "write_json",
                            path = "state.json",
                            content = "{\"version\":1}",
                        },
                        new { type = "copy", from = "bin/game.sh", to = "bin/copy.sh" },
                        new { type = "move", from = "bin/copy.sh", to = "bin/moved.sh" },
                        new
                        {
                            type = "execute",
                            program = "bin/game.sh",
                            args = new[] { "--ok" },
                            workDir = ".",
                            environment = new Dictionary<string, string> { ["OUT"] = output },
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(recipe));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var plan = Payload((await host.RunAsync(
            "--json", "library", "install", "plan", recipePath,
            "--install-dir", install)).StandardOutput);
        plan.GetProperty("recipeId").GetString().Should().Be("installer-test");
        plan.GetProperty("stages").GetArrayLength().Should().Be(2);
        plan.GetProperty("networkBytes").GetInt64().Should().Be(new FileInfo(archive).Length);
        Directory.Exists(install).Should().BeFalse();

        var preview = Payload((await host.RunAsync(
            "--json", "library", "install", "run", recipePath,
            "--install-dir", install)).StandardOutput);
        preview.GetProperty("preview").GetBoolean().Should().BeTrue();
        Directory.Exists(install).Should().BeFalse();

        var run = await host.RunAsync(
            "--json", "library", "install", "run", recipePath,
            "--install-dir", install, "--yes");
        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var result = Payload(run.StandardOutput);
        result.GetProperty("accepted").GetBoolean().Should().BeTrue();
        result.GetProperty("status").GetString().Should().Be("succeeded");
        result.GetProperty("gameId").GetString().Should().Be("installed");
        (await File.ReadAllTextAsync(Path.Combine(install, "config.ini"))).Should()
            .Be("key=value\n");
        (await File.ReadAllTextAsync(Path.Combine(install, "state.json"))).Should()
            .Contain("\"version\": 1");
        File.Exists(Path.Combine(install, "bin", "moved.sh")).Should().BeTrue();
        File.Exists(Path.Combine(install, "bin", "copy.sh")).Should().BeFalse();
        (await File.ReadAllTextAsync(output)).Should().Be("ran");

        var status = Payload((await host.RunAsync(
            "--json", "library", "install", "status", "installer-test")).StandardOutput);
        status.GetProperty("status").GetString().Should().Be("succeeded");
        var games = Payload((await host.RunAsync(
            "--json", "library", "status", "installed")).StandardOutput);
        games.GetProperty("executable").GetString().Should()
            .Be(Path.Combine(install, "bin", "game.sh"));
    }

    [Fact]
    public async Task InstallerRefusesAnUnownedRootAndChecksumMismatch()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var archive = Path.Combine(root, "payload.zip");
        Directory.CreateDirectory(root);
        await using (var zip = new ZipArchive(
            File.Create(archive), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("bin/game");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("#!/bin/sh\nexit 0\n");
        }

        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "user-file"), "owned");
        var recipePath = Path.Combine(root, "recipe.json");
        var recipe = new
        {
            schemaVersion = 1,
            id = "installer-root",
            name = "Installer Root",
            stages = new object[]
            {
                new
                {
                    name = "fetch",
                    steps = new object[]
                    {
                        new
                        {
                            type = "download",
                            url = new Uri(archive).AbsoluteUri,
                            hash = new string('0', 64),
                            hashAlgorithm = "sha256",
                            to = "payload.zip",
                            bytes = 1,
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(recipe));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var refused = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");
        refused.Succeeded.Should().BeFalse();
        (refused.StandardOutput + refused.StandardError).Should()
            .Contain(InstallerErrors.RootNotOwned);
        (await File.ReadAllTextAsync(Path.Combine(install, "user-file"))).Should().Be("owned");

        var empty = Path.Combine(root, "empty");
        var checksum = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", empty, "--yes");
        checksum.Succeeded.Should().BeFalse();
        (checksum.StandardOutput + checksum.StandardError).Should()
            .Contain(InstallerErrors.ChecksumMismatch);
        var state = Payload((await host.RunAsync(
            "--json", "library", "install", "status", "installer-root")).StandardOutput);
        state.GetProperty("status").GetString().Should().Be("failed");
    }

    [Fact]
    public async Task InstallerRefusesToWriteThroughASymlinkedParent()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var install = Path.Combine(root, "install");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(install, ".rook"));
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(install, ".rook", "install.json"), "{}");
        Directory.CreateSymbolicLink(Path.Combine(install, "bin"), outside);
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-symlink",
            name = "Installer Symlink",
            stages = new object[]
            {
                new
                {
                    name = "configure",
                    steps = new object[]
                    {
                        new
                        {
                            type = "write_file",
                            path = "bin/escape.txt",
                            content = "escaped\n",
                        },
                    },
                },
            },
        }));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain(InstallerErrors.PathEscape);
        File.Exists(Path.Combine(outside, "escape.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task ArtworkCacheRefusesASymlinkedCacheChild()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var logo = Path.Combine(root, "logo.png");
        await File.WriteAllBytesAsync(logo, TinyPng());
        var cache = Path.Combine(root, "artwork");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(cache, "demo"), outside);
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_LIBRARY_ARTWORK"] = cache,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var add = await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--logo", logo);
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var cached = await host.RunAsync(
            "--json", "library", "artwork", "cache", "--id", "demo", "--yes");

        cached.Succeeded.Should().BeFalse();
        (cached.StandardOutput + cached.StandardError).Should()
            .Contain(LocalGameErrors.ArtworkFailed);
        File.Exists(Path.Combine(outside, "logo.png")).Should().BeFalse();
    }

    [Fact]
    public async Task InstallerRefusesToExtractThroughASymlinkedDestination()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var install = Path.Combine(root, "install");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(install, ".rook"));
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(install, ".rook", "install.json"), "{}");
        Directory.CreateSymbolicLink(Path.Combine(install, "bin"), outside);

        var archive = Path.Combine(root, "payload.zip");
        await using (var zip = new ZipArchive(File.Create(archive), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("game.txt");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("payload");
        }

        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-extract-symlink",
            name = "Installer Extract Symlink",
            stages = new object[]
            {
                new
                {
                    name = "fetch",
                    steps = new object[]
                    {
                        new
                        {
                            type = "download",
                            url = new Uri(archive).AbsoluteUri,
                            hash,
                            hashAlgorithm = "sha256",
                            to = "payload.zip",
                            bytes = new FileInfo(archive).Length,
                        },
                        new { type = "extract", archive = "payload.zip", to = "bin" },
                    },
                },
            },
        }));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain(InstallerErrors.PathEscape);
        Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
    }

    [Fact]
    public async Task InstallerExtractRefusesAnUnsupportedArchiveFormat()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(Path.Combine(install, ".rook"));
        await File.WriteAllTextAsync(Path.Combine(install, ".rook", "install.json"), "{}");
        var archive = Path.Combine(root, "payload.7z");
        var payload = new byte[1024];
        Array.Fill(payload, (byte)0xAA);
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }.CopyTo(payload, 0);
        await File.WriteAllBytesAsync(archive, payload);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(await File.ReadAllBytesAsync(archive)));
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-extract-unsupported",
            name = "Installer Extract Unsupported",
            stages = new object[]
            {
                new
                {
                    name = "fetch",
                    steps = new object[]
                    {
                        new
                        {
                            type = "download",
                            url = new Uri(archive).AbsoluteUri,
                            hash,
                            hashAlgorithm = "sha256",
                            to = "payload.7z",
                            bytes = new FileInfo(archive).Length,
                        },
                        new { type = "extract", archive = "payload.7z", to = "." },
                    },
                },
            },
        }));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should().Contain(InstallerErrors.ArchiveInvalid);
    }

    [Fact]
    public async Task InstallerCopyPreservesUnixModes()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(Path.Combine(install, ".rook"));
        await File.WriteAllTextAsync(Path.Combine(install, ".rook", "install.json"), "{}");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        var single = Path.Combine(install, "single.sh");
        await File.WriteAllTextAsync(single, "#!/bin/sh\n");
        File.SetUnixFileMode(single, mode);
        var tree = Path.Combine(install, "tree");
        Directory.CreateDirectory(Path.Combine(tree, "nested"));
        Directory.CreateDirectory(Path.Combine(tree, "empty"));
        var tool = Path.Combine(tree, "nested", "tool.sh");
        await File.WriteAllTextAsync(tool, "#!/bin/sh\n");
        File.SetUnixFileMode(tool, mode);

        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-modes",
            name = "Installer Modes",
            stages = new object[]
            {
                new
                {
                    name = "copy",
                    steps = new object[]
                    {
                        new { type = "copy", from = "single.sh", to = "bin/single.sh" },
                        new { type = "copy", from = "tree", to = "bin/tree" },
                        new { type = "move", from = "bin/tree", to = "bin/moved-tree" },
                    },
                },
            },
        }));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        File.GetUnixFileMode(Path.Combine(install, "bin", "single.sh")).Should().Be(mode);
        File.GetUnixFileMode(Path.Combine(install, "bin", "moved-tree", "nested", "tool.sh"))
            .Should().Be(mode);
        Directory.Exists(Path.Combine(install, "bin", "moved-tree", "empty")).Should().BeTrue();
        Directory.Exists(Path.Combine(install, "bin", "tree")).Should().BeFalse();
    }

    [Fact]
    public async Task InstallerCaseOnlyMoveIsANoOp()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(Path.Combine(install, ".rook"));
        await File.WriteAllTextAsync(Path.Combine(install, ".rook", "install.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(install, "Tool.txt"), "keep");
        var recipePath = Path.Combine(root, "recipe.json");
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "installer-case-move",
            name = "Installer Case Move",
            stages = new object[]
            {
                new
                {
                    name = "move",
                    steps = new object[]
                    {
                        new { type = "move", from = "Tool.txt", to = "tool.txt" },
                    },
                },
            },
        }));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var run = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        (await File.ReadAllTextAsync(Path.Combine(install, "Tool.txt"))).Should().Be("keep");
    }

    [Fact]
    public async Task ImportsEpicManifests()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var manifests = Path.Combine(root, "manifests");
        var install = Path.Combine(root, "Epic Game");
        var executable = Path.Combine(install, "Game", "game.exe");
        Directory.CreateDirectory(manifests);
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, "PE");
        File.WriteAllText(
            Path.Combine(manifests, "EpicGame.item"),
            JsonSerializer.Serialize(new
            {
                AppName = "EpicGame",
                DisplayName = "Epic Game",
                InstallLocation = install,
                LaunchExecutable = "Game/game.exe",
                LaunchWorkingDirectory = "Game",
                IsIncompleteInstall = false,
            }));
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_EPIC_MANIFESTS"] = manifests,
        };
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var imported = await host.RunAsync(
            "--json", "library", "import", "--from", "epic", "--yes");
        imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
        Payload(imported.StandardOutput).GetProperty("imported").GetInt32().Should().Be(1);

        var status = Payload((await host.RunAsync(
            "--json", "library", "status", "epic-epicgame")).StandardOutput);
        status.GetProperty("name").GetString().Should().Be("Epic Game");
        status.GetProperty("platform").GetString().Should().Be("Windows");
        status.GetProperty("executable").GetString().Should().Be(executable);
        status.GetProperty("runner").GetString().Should().Be(
            OperatingSystem.IsWindows() ? "native" : "wine");
    }

    [Fact]
    public void InstallerRecipeRejectsWineArchForANonWineGame()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var recipePath = Path.Combine(root, "wine-arch.json");
        File.WriteAllText(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "wine-arch",
            name = "Wine arch",
            game = new { runnerKind = "proton", wineArch = "win64" },
            stages = new object[]
            {
                new
                {
                    name = "stage",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "ok.txt", content = "ok" },
                    },
                },
            },
        }));

        var action = () => LibraryInstallerRecipe.Load(recipePath);

        action.Should().Throw<InstallerException>()
            .Which.Code.Should().Be(InstallerErrors.RecipeInvalid);
        action.Should().Throw<InstallerException>()
            .Which.Message.Should().Contain("wineArch");
    }

    [Fact]
    public void InstallerRecipeRejectsMalformedEnvironmentKeys()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var recipePath = Path.Combine(root, "environment.json");
        File.WriteAllText(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "environment",
            name = "Environment",
            game = new
            {
                runnerKind = "native",
                environment = new Dictionary<string, string>
                {
                    ["BAD=KEY"] = "value",
                },
            },
            stages = new object[]
            {
                new
                {
                    name = "stage",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "ok.txt", content = "ok" },
                    },
                },
            },
        }));

        var action = () => LibraryInstallerRecipe.Load(recipePath);

        action.Should().Throw<InstallerException>()
            .Which.Code.Should().Be(InstallerErrors.RecipeInvalid);
        action.Should().Throw<InstallerException>()
            .Which.Message.Should().Contain("environment");
    }

    [Fact]
    public void InstallerRecipeRejectsAPathThatEscapesTheRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var recipePath = Path.Combine(root, "escape.json");
        File.WriteAllText(recipePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "escape",
            name = "Escape",
            stages = new object[]
            {
                new
                {
                    name = "bad",
                    steps = new object[]
                    {
                        new { type = "write_file", path = "../outside", content = "no" },
                    },
                },
            },
        }));

        var action = () => LibraryInstallerRecipe.Load(recipePath);

        action.Should().Throw<InstallerException>()
            .Which.Code.Should().Be(InstallerErrors.PathEscape);
    }

    [Fact]
    public async Task InstallerRepairResumesAtTheFailedStep()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var install = Path.Combine(root, "install");
        var marker = Path.Combine(root, "allow");
        var output = Path.Combine(root, "repaired.txt");
        var recipePath = Path.Combine(root, "recipe.json");
        var recipe = new
        {
            schemaVersion = 1,
            id = "installer-repair",
            name = "Installer Repair",
            stages = new object[]
            {
                new
                {
                    name = "script",
                    steps = new object[]
                    {
                        new
                        {
                            type = "write_file",
                            path = "bin/fail.sh",
                            content = "#!/bin/sh\n[ -f \"$ALLOW\" ] || exit 7\nprintf repaired > \"$OUT\"\n",
                        },
                        new { type = "chmodx", path = "bin/fail.sh" },
                    },
                },
                new
                {
                    name = "irreversible",
                    irreversible = true,
                    consent = "Run the installer script",
                    steps = new object[]
                    {
                        new
                        {
                            type = "execute",
                            program = "bin/fail.sh",
                            workDir = ".",
                            environment = new Dictionary<string, string>
                            {
                                ["ALLOW"] = marker,
                                ["OUT"] = output,
                            },
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(recipe));
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var failed = await host.RunAsync(
            "library", "install", "run", recipePath, "--install-dir", install, "--yes");
        failed.Succeeded.Should().BeFalse();
        (failed.StandardOutput + failed.StandardError).Should()
            .Contain(InstallerErrors.ExecuteFailed);
        var state = Payload((await host.RunAsync(
            "--json", "library", "install", "status", "installer-repair")).StandardOutput);
        state.GetProperty("status").GetString().Should().Be("failed");
        state.GetProperty("stageIndex").GetInt32().Should().Be(1);
        state.GetProperty("stepIndex").GetInt32().Should().Be(0);

        await File.WriteAllTextAsync(marker, "allowed");
        var repaired = await host.RunAsync(
            "--json", "library", "install", "repair", "installer-repair", "--yes");
        repaired.Succeeded.Should().BeTrue(
            repaired.StandardOutput + repaired.StandardError);
        var payload = Payload(repaired.StandardOutput);
        payload.GetProperty("status").GetString().Should().Be("succeeded");
        payload.GetProperty("stepsCompleted").GetInt32().Should().Be(3);
        (await File.ReadAllTextAsync(output)).Should().Be("repaired");
    }

    [Fact]
    public async Task YamlInstallerRecipeLoadsAndPlans()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-installer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var recipePath = Path.Combine(root, "recipe.yaml");
        await File.WriteAllTextAsync(recipePath,
            """
            schemaVersion: 1
            id: yaml-test
            name: YAML Test
            stages:
              - name: Configure
                consent: Write configuration
                steps:
                  - type: write_file
                    path: game/config.ini
                    content: |
                      mode=test
                  - type: write_json
                    path: game/state.json
                    content: '{"ready":true}'
            """);
        var settings = ComponentSettings(root, Path.Combine(root, "components.json"));
        settings["RL_COMPONENTS_CATALOG"] = "";
        settings["RL_LIBRARY_ROOT"] = Path.Combine(root, "library");
        settings["RL_INSTALLER_CACHE"] = Path.Combine(root, "installer-cache");
        await using var host = await StartAsync(
            new ModuleServices(), settings, settings.Keys.ToArray());

        var plan = Payload((await host.RunAsync(
            "--json", "library", "install", "plan", recipePath,
            "--install-dir", Path.Combine(root, "install"))).StandardOutput);
        plan.GetProperty("recipeId").GetString().Should().Be("yaml-test");
        plan.GetProperty("stages")[0].GetProperty("steps").GetInt32().Should().Be(2);

        var run = await host.RunAsync(
            "--json", "library", "install", "run", recipePath,
            "--install-dir", Path.Combine(root, "install"), "--yes");
        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        (await File.ReadAllTextAsync(Path.Combine(root, "install", "game", "config.ini")))
            .Should().Be("mode=test\n");
    }

    private static async Task<string> WaitForTextAsync(string path, string text)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (File.Exists(path))
            {
                var content = await File.ReadAllTextAsync(path);
                if (content.Contains(text, StringComparison.Ordinal))
                    return content;
            }

            await Task.Delay(20);
        }

        return File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void CreateLutrisDatabase(string path, string configPath)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE games (
                id INTEGER PRIMARY KEY, name TEXT, slug TEXT, runner TEXT,
                executable TEXT, directory TEXT, configpath TEXT, installed INTEGER,
                playtime INTEGER, lastplayed INTEGER, installed_at TEXT, hidden INTEGER);
            INSERT INTO games
                (id, name, slug, runner, executable, directory, configpath, installed,
                 playtime, lastplayed, installed_at, hidden)
            VALUES (1, 'Skyrim', 'skyrim', 'wine', '', '/tmp', $config, 1,
                    3600, 1700000000, '2023-11-14T22:13:20+00:00', 0);
            """;
        command.Parameters.AddWithValue("$config", configPath);
        command.ExecuteNonQuery();
    }

    private static byte[] ShortcutsVdf(string executable)
    {
        var bytes = new List<byte>();
        void CString(string value)
        {
            bytes.AddRange(Encoding.UTF8.GetBytes(value));
            bytes.Add(0);
        }

        void ObjectStart(string key)
        {
            bytes.Add(0x00);
            CString(key);
        }

        void String(string key, string value)
        {
            bytes.Add(0x01);
            CString(key);
            CString(value);
        }

        void Integer(string key, int value)
        {
            bytes.Add(0x02);
            CString(key);
            bytes.AddRange(BitConverter.GetBytes(value));
        }

        ObjectStart("shortcuts");
        ObjectStart("0");
        String("AppName", "Shortcut");
        String("Exe", "\"" + executable + "\"");
        String("StartDir", "/tmp");
        String("LaunchOptions", "--foo");
        Integer("appid", 42);
        Integer("IsHidden", 0);
        bytes.Add(0x08);
        bytes.Add(0x08);
        return bytes.ToArray();
    }

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static bool ExecutableOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        return !string.IsNullOrEmpty(path)
            && path
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => Path.Combine(directory, name))
                .Any(File.Exists);
    }

    private static async Task<ModuleTestHost> StartAsync(
        ModuleServices services,
        IReadOnlyDictionary<string, string>? configuration = null,
        IReadOnlyList<string>? settings = null) =>
        await ModuleTestHost.StartAsync(
            new CombinedLibraryModule(
                new LibraryModule(),
                new LocalLibraryModule(),
                new ProtonCompatibilityModule(),
                new ImportLibraryModule(),
                new InstallLibraryModule(),
                new MetadataLibraryModule()),
            new ModuleTestHostOptions
            {
                Services = services,
                Configuration = configuration
                    ?? new Dictionary<string, string>(StringComparer.Ordinal),
                Settings = settings ?? [],
            });

    private static string OverlayWriterPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
            && !File.Exists(Path.Combine(directory.FullName, "rook-modules.slnx")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName
            ?? throw new InvalidOperationException("Could not locate the rook-modules root.");
        return Path.Combine(
            root,
            "tools",
            "Re.Module.Library.OverlayWriter",
            "bin",
            configuration,
            "net10.0",
            "Re.Module.Library.OverlayWriter.dll");
    }

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").Clone();
    }

    private sealed class CombinedLibraryModule(params ILauncherModule[] modules)
        : ILauncherModule
    {
        public string Id => "library.tests";

        public IReadOnlyList<ModuleCommandGroup> Groups =>
            modules.SelectMany(module => module.Groups).ToArray();

        public void Configure(IModuleConfiguration builder)
        {
            foreach (var module in modules)
                module.Configure(builder);
        }
    }

    private sealed class FakeGameStatus(string id, string name, string? next = null) : IGameStatus
    {
        public string Id { get; } = id;

        public string DisplayName { get; } = name;

        public string? Source { get; init; }

        public string? Kind { get; init; }

        public string? OwningStore { get; init; }

        public GameExternalIdentity? ExternalIdentity { get; init; }
        public string? Companion { get; init; }
        public IReadOnlyDictionary<string, string> TargetFacts { get; init; } = new Dictionary<string, string>();

        public Task<GameStatus> InspectAsync(CancellationToken ct = default) =>
            Task.FromResult(new GameStatus(
                Id,
                DisplayName,
                Ready: true,
                Summary: "Ready to play",
                Steps: [new ReadinessStep("Ready", true, null)],
                Next: next)
            {
                Targets =
                [
                    new GameTarget(
                        Id,
                        DisplayName,
                        "main",
                        "Main",
                        GameTargetKind.Global,
                        GameTargetIsolation.GlobalMutation,
                        Version: "1.0",
                        ContentCount: 0,
                        Active: true)
                    {
                        Capabilities = [GameTargetCapabilities.Launch],
                        Facts = TargetFacts,
                    },
                ],
                SelectedInstanceId = "main",
                Capabilities = new GameCapabilities
                {
                    CanLaunch = true,
                    SupervisesProcess = true,
                    ManagesInstall = true,
                },
                OwningStore = OwningStore,
                Source = Source,
                Kind = Kind,
                ExternalIdentity = ExternalIdentity,
                InstallState = LauncherGameInstallState.Installed,
                Facts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["source"] = Source ?? "module",
                    ["kind"] = Kind ?? "module",
                    ["library.companion"] = Companion ?? "",
                },
            });
    }

    private sealed class FakeManagedProcesses(params ManagedProcessStatus[] statuses)
        : IManagedProcessHost
    {
        public List<string> Stopped { get; } = [];

        public Task<ManagedProcessStatus> StartAsync(
            ManagedProcessSpec spec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<ManagedProcessStatus> List() => statuses;

        public ManagedProcessStatus? Find(string id) =>
            statuses.FirstOrDefault(status => status.SessionId == id);

        public Task StopAsync(string id, CancellationToken ct = default)
        {
            Stopped.Add(id);
            return Task.CompletedTask;
        }

        public Task<string> ReadOutputAsync(
            string id, int maxChars = 64 * 1024, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);
    }

    private sealed class FakeSession(string id) : IProcessSession
    {
        public string Id { get; } = id;

        public int? ProcessId { get; set; } = 4242;

        public bool HasExited { get; set; }

        public int? ExitCode { get; set; }

        public int StopCalls { get; private set; }

        public string? OutputPath => null;

        public Task<ProcessSessionResult> WaitAsync(CancellationToken ct = default) =>
            Task.FromResult(new ProcessSessionResult(
                true, ExitCode == 0, ExitCode, null, TimeSpan.Zero));

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            HasExited = true;
            ExitCode ??= 0;
            return Task.CompletedTask;
        }

        public Task<string> ReadOutputAsync(int maxChars = 64 * 1024, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeProcesses(params IProcessSession[] sessions) : IProcessSessions
    {
        public ProcessSessionSpec? LastSpec { get; private set; }

        public Task<IProcessSession> StartAsync(ProcessSessionSpec spec, CancellationToken ct = default)
        {
            LastSpec = spec;
            return Task.FromResult(sessions[0]);
        }

        public IReadOnlyList<IProcessSession> List() => sessions;

        public IProcessSession? Find(string id) =>
            sessions.FirstOrDefault(session => session.Id == id);
    }

    private sealed class FakePlayTracker : IPlayTracker
    {
        private PlaySessionStart? _last;

        public bool AlreadyFinished { get; init; }

        public List<PlaySessionStart> Begins { get; } = [];

        public List<PlaySessionFinish> Finishes { get; } = [];

        public Task<PlaySession> BeginAsync(
            PlaySessionStart start, CancellationToken ct = default)
        {
            Begins.Add(start);
            _last = start;
            return Task.FromResult(Session(
                start.SessionId ?? "play", start, PlaySessionStates.Running));
        }

        public Task<PlaySession?> AttachProcessAsync(
            string sessionId,
            int processId,
            DateTimeOffset? processStartedAt,
            CancellationToken ct = default) =>
            Task.FromResult<PlaySession?>(null);

        public Task HeartbeatAsync(string sessionId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<PlaySession?> FinishAsync(
            string sessionId, PlaySessionFinish finish, CancellationToken ct = default)
        {
            Finishes.Add(finish);
            var start = _last ?? new PlaySessionStart("demo", "Demo");
            return Task.FromResult<PlaySession?>(Session(
                sessionId,
                start,
                AlreadyFinished ? PlaySessionStates.Exited : finish.State,
                finish));
        }

        private static PlaySession Session(
            string id,
            PlaySessionStart start,
            string state,
            PlaySessionFinish? finish = null) =>
            new(
                id,
                start.GameId,
                start.GameName,
                start.InstanceId,
                start.InstanceName,
                start.AccountId,
                start.Version,
                start.Loader,
                start.Source,
                start.Tracking,
                state,
                start.StartedAt ?? DateTimeOffset.UtcNow,
                finish?.EndedAt,
                (long)(finish?.Duration?.TotalSeconds ?? 0),
                start.ProcessId,
                start.ProcessStartedAt,
                null,
                finish?.ExitCode,
                finish?.Error);
    }

    private sealed class StubHttpHandler(string body) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class StateWriteFailingStore(IStore inner) : IStore
    {
        public Task<T?> GetAsync<T>(EntityRef entity, CancellationToken ct = default)
            where T : class =>
            inner.GetAsync<T>(entity, ct);

        public Task SetAsync<T>(EntityRef entity, T value, CancellationToken ct = default)
            where T : class =>
            typeof(T) == typeof(LibraryOverlayState)
                ? throw new IOException("The overlay generation row is unavailable.")
                : inner.SetAsync(entity, value, ct);

        public Task<bool> DeleteAsync<T>(EntityRef entity, CancellationToken ct = default)
            where T : class =>
            inner.DeleteAsync<T>(entity, ct);

        public IAsyncEnumerable<(EntityRef Entity, T Value)> QueryAsync<T>(
            CancellationToken ct = default)
            where T : class =>
            inner.QueryAsync<T>(ct);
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

    private sealed class RouteHttpHandler(
        Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(route(request));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
}
