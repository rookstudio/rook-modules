using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Testing;

namespace Re.Module.Library.Tests;

public sealed class LibraryModuleTests
{
    [Fact]
    public void ConformancePassesAndDeclaresFiveUseCases()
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
        await store.SetAsync(
            new EntityRef(LibraryRepository.Kind, "demo"),
            new LocalGame("demo", "Demo", "/bin/true"));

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

    private static async Task<ModuleTestHost> StartAsync(ModuleServices services) =>
        await ModuleTestHost.StartAsync(
            new LibraryModule(),
            new ModuleTestHostOptions { Services = services });

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload").Clone();
    }
}
