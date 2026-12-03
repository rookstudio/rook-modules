using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Re.Abi;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform.Local;
using Re.Product;
using Re.Testing;

namespace Re.Module.Library.Tests;

public sealed class LibraryModuleTests
{
    [Fact]
    public void ConformancePassesAndDeclaresTheLibraryUseCases()
    {
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());

        var report = ModuleConformance.Inspect(new LibraryModule(), services, ModuleKind.Extension);

        report.IsValid.Should().BeTrue(
            string.Join("; ", report.Issues.Select(issue => issue.Message)));
        report.Commands
            .Select(type => type.GetCustomAttributes(typeof(CommandAttribute), false)
                .Cast<CommandAttribute>()
                .Single().Id)
            .Should().BeEquivalentTo(
            [
                "re.product/library.add",
                "re.product/library.list",
                "re.product/library.status",
                "re.product/library.set",
                "re.product/library.profile.add",
                "re.product/library.profile.set",
                "re.product/library.profile.remove",
                "re.product/library.profile.use",
                "re.product/library.runner.list",
                "re.product/library.runner.catalog",
                "re.product/library.runner.update",
                "re.product/library.runner.install",
                "re.product/library.runner.remove",
                "re.product/library.prefix.init",
                "re.product/library.export",
                "re.product/library.import",
                "re.product/library.play",
                "re.product/library.remove",
            ]);
        new LibraryModule().Groups.Should().ContainSingle().Which.Rank.Should().Be(35);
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

        var launch = await host.RunAsync("--json", "library", "play", "demo", "--allow-launch");
        launch.Succeeded.Should().BeTrue(launch.StandardOutput + launch.StandardError);
        var launched = Payload(launch.StandardOutput);
        launched.GetProperty("accepted").GetBoolean().Should().BeTrue();
        launched.GetProperty("processId").GetString().Should().NotBeNullOrWhiteSpace();
        launched.GetProperty("status").GetProperty("launchCount").GetInt32().Should().Be(1);

        var removeRefused = await host.RunAsync("library", "remove", "demo");
        removeRefused.Succeeded.Should().BeFalse();
        removeRefused.StandardOutput.Should().Contain(LocalGameErrors.RemoveConfirmation);

        var remove = await host.RunAsync("library", "remove", "demo", "--yes");
        remove.Succeeded.Should().BeTrue(remove.StandardOutput + remove.StandardError);
        (await host.RunAsync("library", "status", "demo")).Succeeded.Should().BeFalse();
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
            new EntityRef(LibraryRepository.Kind, "demo"),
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

        var game = host.Games.Should().ContainSingle().Subject;
        game.Id.Should().Be("library:demo");
        game.DisplayName.Should().Be("Demo");
        var state = await game.InspectGameAsync();
        state.Ready.Should().BeTrue();
        state.InstallState.Should().Be(LauncherGameInstallState.Installed);
        state.Capabilities.ManagesLaunch.Should().BeTrue();
        state.Capabilities.ManagesInstall.Should().BeFalse();
        state.Next.Should().Be("rl library play demo --allow-launch");
        state.Image.Should().NotBeNull();
        state.Image!.Source.Should().Be(logo);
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
            var first = new LibraryRepository(new SqliteAppStore(database));
            var second = new LibraryRepository(new SqliteAppStore(database));
            var game = new LocalGame(
                "demo",
                "Demo",
                Profiles:
                [
                    new LocalLaunchProfile("default", "Default", "/bin/true", IsDefault: true),
                ]);

            var adds = await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
                (index % 2 == 0 ? first : second).TryAddAsync(game)));
            adds.Count(added => added).Should().Be(1);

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
    public async Task DoctorReportsAMissingLocalExecutable()
    {
        var store = new InMemoryStore();
        var repository = new LibraryRepository(store);
        await repository.SaveAsync(new LocalGame(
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
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data", "lutris");
        var config = Path.Combine(root, "config", "lutris");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(config, "games"));
        var icon = Path.Combine(root, "icon.png");
        File.WriteAllBytes(icon, TinyPng());
        var configPath = Path.Combine(config, "games", "skyrim-1.yml");
        File.WriteAllText(
            configPath,
            """
            game:
              exe: /bin/true
              args: --foo
              working_dir: /tmp
              icon: PLACEHOLDER
              launch_configs:
              - args: --editor
                exe: /bin/false
              - args: --mission
                exe: /bin/false
            system:
              prefix: /tmp/prefix
              env:
                DXVK_HUD: fps
            """.Replace("PLACEHOLDER", icon, StringComparison.Ordinal));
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
        (await host.RunAsync("library", "list")).StandardOutput.Should().Contain("No entries");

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
        statusPayload.GetProperty("command").GetString().Should().Be("wine /bin/true --foo");
        statusPayload.GetProperty("logoPath").GetString().Should().Be(icon);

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
        File.WriteAllBytes(Path.Combine(shortcuts, "shortcuts.vdf"), ShortcutsVdf());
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
        statusPayload.GetProperty("command").GetString().Should().Be("/bin/true --foo");
    }


    [Fact]
    public async Task ImportRejectsUnknownSourcesAndEmptySteamShortcutSets()
    {
        await using var host = await StartAsync(new ModuleServices());
        var bad = await host.RunAsync("library", "import", "--from", "gog");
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
        await using var host = await StartAsync(new ModuleServices());

        var factorio = await host.RunAsync(
            "library", "add", "factorio", "--name", "Factorio",
            "--executable", "/bin/true", "--year", "2020", "--developer", "Wube",
            "--platform", "Linux", "--genre", "simulation,automation",
            "--category", "sim", "--tag", "modded", "--favorite",
            "--description", "Factory game");
        factorio.Succeeded.Should().BeTrue(factorio.StandardOutput + factorio.StandardError);

        var other = await host.RunAsync(
            "library", "add", "other", "--name", "Other Game",
            "--executable", "/bin/true", "--year", "1999", "--platform", "Windows");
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
            "--name", "Modded", "--executable", "/bin/true", "--args", "-m mods");
        profile.Succeeded.Should().BeTrue(profile.StandardOutput + profile.StandardError);

        var use = await host.RunAsync("library", "profile", "use", "factorio", "modded");
        use.Succeeded.Should().BeTrue(use.StandardOutput + use.StandardError);

        var status = await host.RunAsync("--json", "library", "status", "factorio");
        var statusPayload = Payload(status.StandardOutput);
        statusPayload.GetProperty("defaultProfileId").GetString().Should().Be("modded");
        statusPayload.GetProperty("profiles").GetArrayLength().Should().Be(2);
        statusPayload.GetProperty("command").GetString().Should().Be("/bin/true -m mods");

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
            "--json", "library", "status", "demo", "--profile", "modded")).StandardOutput);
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
            entry.GetProperty("id").GetString() == "wine-ge-8-26"
            && entry.GetProperty("kind").GetString() == "wine"
            && entry.GetProperty("hashAlgorithm").GetString() == "sha512");
        entries.Should().Contain(entry =>
            entry.GetProperty("id").GetString() == "proton-ge-11-16"
            && entry.GetProperty("kind").GetString() == "proton");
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
                executable TEXT, directory TEXT, configpath TEXT, installed INTEGER);
            INSERT INTO games
                (id, name, slug, runner, executable, directory, configpath, installed)
            VALUES (1, 'Skyrim', 'skyrim', 'wine', '', '/tmp', $config, 1);
            """;
        command.Parameters.AddWithValue("$config", configPath);
        command.ExecuteNonQuery();
    }

    private static byte[] ShortcutsVdf()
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
        String("Exe", "\"/bin/true\"");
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

    private static async Task<ModuleTestHost> StartAsync(
        ModuleServices services,
        IReadOnlyDictionary<string, string>? configuration = null,
        IReadOnlyList<string>? settings = null) =>
        await ModuleTestHost.StartAsync(
            new LibraryModule(),
            new ModuleTestHostOptions
            {
                Services = services,
                Configuration = configuration
                    ?? new Dictionary<string, string>(StringComparer.Ordinal),
                Settings = settings ?? [],
            });

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload").Clone();
    }
}
